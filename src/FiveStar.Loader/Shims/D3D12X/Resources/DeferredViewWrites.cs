// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Loader.Diagnostics;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// What happens to the views in <see cref="DeferredTextureViews"/>: one is remembered when its texture is refused, made
/// due when memory under it is mapped or written, and written before the next submission by <see cref="Writer"/>
/// (<see cref="AddressShaderViews.Replay"/>). A texture registered at a waiting view's address that is not a texture of
/// its levels ends the wait: the game gave the memory to something else. With <c>--trace-views</c> each step of each
/// view is logged (<c>[deferred view]</c>).
/// </summary>
internal sealed unsafe class DeferredViewWrites
{
    private const int MostDetailedMipDword = 4;
    private const int MipLevelsDword = 5;

    private readonly DeferredTextureViews _views;
    private readonly GameMemorySource _source;
    private readonly GpuResourceCounters _counters;
    private readonly LoaderLog _log;
    private readonly Func<long> _present;
    private readonly object _writeGate = new();

    public DeferredViewWrites(DeferredTextureViews views, GameMemorySource source, GpuResourceCounters counters, LoaderLog log, Func<long> present)
    {
        _views = views;
        _source = source;
        _counters = counters;
        _log = log;
        _present = present;
        views.Forgotten = Rewritten;
    }

    /// <summary>The game wrote the descriptor of the waiting <paramref name="view"/> anew (the trace).</summary>
    private void Rewritten(DeferredTextureView view)
    {
        if (Tracing)
        {
            long present = _present();
            Trace(view, $"the game wrote its descriptor anew at present {present}, {present - view.Present} presents after it was made");
        }
    }

    /// <summary>Writes a due view at its handle on a device; null until <see cref="AddressShaderViews"/> exists.</summary>
    public Func<nint, nint, DeferredTextureView, DeferredViewOutcome>? Writer { get; set; }

    private static bool Tracing => DebugLayer.ViewCensus.Enabled;

    /// <summary>
    /// The null view just written at <paramref name="handle"/> stands for the game's view of <paramref name="resource"/>,
    /// whose texture of <paramref name="bytes"/> bytes was refused; <paramref name="order"/> textures were registered before it.
    /// </summary>
    public void Defer(nint handle, ResourceDescription* resource, AddressViewDescription* view, ulong bytes, long order)
    {
        long present = _present();
        var deferred = new DeferredTextureView(_views.NextSequence(), order, present, bytes, *resource, *view);
        _views.Defer(handle, deferred);

        if (Tracing)
        {
            int* dwords = (int*)view;
            _log.Info(string.Create(CultureInfo.InvariantCulture, $"  [deferred view] #{deferred.Sequence} at 0x{deferred.Address:x}, 0x{bytes:x} bytes: {resource->Width}x{resource->Height}x{resource->DepthOrArraySize}, {resource->MipLevels} mips, format {resource->Format}; view format {view->Format}, dimension {view->ViewDimension}, mips {dwords[MostDetailedMipDword]}+{dwords[MipLevelsDword]}; {_source.Describe(deferred.Address)}; made at present {present}{Named(handle)}"));
            Watch(handle);
        }

        // A page mapped between the refusal and this note was not seen.
        if (_source.AnyMapped(deferred.Address, bytes))
        {
            Mapped(deferred.Address, bytes);
        }
    }

    /// <summary>Memory at the range was mapped or written: the views waiting over it are due.</summary>
    public void Mapped(ulong address, ulong bytes)
    {
        if (_views.Count == 0)
        {
            return;
        }

        long present = _present();
        var due = _views.Mapped(address, bytes, present);

        if (!Tracing)
        {
            return;
        }

        foreach (var view in due)
        {
            string left = DeferredTextureViews.Enabled ? string.Empty : "; left null (--no-deferred-views)";
            _log.Info(string.Create(CultureInfo.InvariantCulture, $"  [deferred view] #{view.Sequence} at 0x{view.Address:x}: memory under it mapped at present {present}, {present - view.Present} presents after it was made{left}"));
        }
    }

    /// <summary>
    /// <paramref name="texture"/> was registered: a view waiting at its address that is not a view of its levels (nor it
    /// of the view's) is given up, as its texture would have been retired by this one.
    /// </summary>
    public void Registered(GpuTexture texture)
    {
        if (_views.Count == 0)
        {
            return;
        }

        foreach (var (handle, view) in _views.StartingAt(texture.Address))
        {
            if (!Related(view, texture) && _views.Remove(handle, view))
            {
                Dropped(view, $"a {texture.Console.Width}x{texture.Console.Height} texture of format {texture.Console.Format} was made at its address");
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="texture"/>, read from memory, is the texture <paramref name="view"/> names, one of its
    /// smaller levels, or one with more of them: another view of the same memory made it.
    /// </summary>
    public static bool Related(DeferredTextureView view, GpuTexture texture)
    {
        if (texture.GpuWritten || texture.Address != view.Address)
        {
            return false;
        }

        return texture.Matches(view.Address, view.Resource) || ResidentLevels.Dropped(view.Resource, texture.Console) >= 0 || ResidentLevels.Dropped(texture.Console, view.Resource) >= 0;
    }

    /// <summary>Before a submission: the due views are written on <paramref name="device"/>.</summary>
    public void Write(nint device)
    {
        var writer = Writer;

        if (_views.Count == 0)
        {
            return;
        }

        lock (_writeGate)
        {
            foreach (var (handle, view) in _views.TakeDue())
            {
                // Written anew meanwhile, or left null on purpose.
                if (writer is null || !DeferredTextureViews.Enabled || _views.At(handle) != view)
                {
                    continue;
                }

                Written(handle, view, writer(device, handle, view));
            }
        }
    }

    private void Written(nint handle, DeferredTextureView view, DeferredViewOutcome outcome)
    {
        switch (outcome)
        {
            case DeferredViewOutcome.Written:
                _counters.Add(GpuResourceEvent.ViewDeferredWritten);
                Trace(view, $"written over its texture at present {_present()}{Named(handle)}");

                break;
            case DeferredViewOutcome.Waiting:
                view.Due = false;

                break;
            default:
                if (_views.Remove(handle, view))
                {
                    Dropped(view, "no texture of it can be made now");
                }

                break;
        }
    }

    private void Dropped(DeferredTextureView view, string why)
    {
        _counters.Add(GpuResourceEvent.ViewDeferredDropped);
        Trace(view, $"given up at present {_present()}: {why}");
    }

    private void Trace(DeferredTextureView view, string what)
    {
        if (Tracing)
        {
            _log.Info(string.Create(CultureInfo.InvariantCulture, $"  [deferred view] #{view.Sequence} at 0x{view.Address:x}: {what}"));
        }
    }

    /// <summary>
    /// "deferred views: N waiting (M with a page mapped and not yet due), W written once mapped, D given up": M is
    /// what would read zeros although the console reads memory, and stays 0.
    /// </summary>
    public string Summary
    {
        get
        {
            long deferred = _counters[GpuResourceEvent.ViewDeferred];

            if (deferred == 0)
            {
                return "no views deferred";
            }

            int waiting = 0;
            int mapped = 0;
            int named = 0;
            int read = 0;
            long recent = _present() - DebugLayer.DeferredViewReads.RecentPresents;

            foreach (var (handle, view) in _views.All())
            {
                bool left = !view.Due && _source.AnyMapped(view.Address, view.Bytes);
                waiting++;

                if (!left && (!view.Due || DeferredTextureViews.Enabled))
                {
                    continue;
                }

                mapped++;

                if (References(handle) == true)
                {
                    named++;
                }

                if (Volatile.Read(ref view.ReadPresent) >= Math.Max(0, recent))
                {
                    read++;
                }
            }

            string reads = string.Empty;

            if (Tracing)
            {
                reads = string.Create(CultureInfo.InvariantCulture, $"; {read} of those left null read by a draw in the last {DebugLayer.DeferredViewReads.RecentPresents} presents{DebugLayer.DeferredViewReads.Summary}");
            }

            return string.Create(CultureInfo.InvariantCulture, $"deferred views: {deferred} made, {waiting} descriptors waiting ({mapped} left null with a page mapped, {named} of those named by a view record), {_counters[GpuResourceEvent.ViewDeferredWritten]} written once mapped, {_views.Rewritten} written anew by the game first, {_counters[GpuResourceEvent.ViewDeferredDropped]} given up{reads}");
        }
    }

    /// <summary>With the trace: records naming the descriptor at <paramref name="handle"/> are marked, so the draws that read it are found (<see cref="DebugLayer.DeferredViewReads"/>).</summary>
    private static void Watch(nint handle)
    {
        if (References(handle, out uint index) is not null)
        {
            ShimContext.ActiveRuntime?.D3D12X.Bindings.Window.Records.Watch(index);
        }
    }

    /// <summary>"; heap index N, named by a view record" for the trace; empty without a mirrored window.</summary>
    private static string Named(nint handle)
    {
        bool? named = References(handle, out uint index);

        if (named is null)
        {
            return string.Empty;
        }

        string records = named.Value ? "named by a view record" : "no view record names it";

        return string.Create(CultureInfo.InvariantCulture, $"; desktop heap index {index}, {records}");
    }

    private static bool? References(nint handle)
    {
        return References(handle, out _);
    }

    /// <summary>
    /// Whether a view record of the window names the descriptor at <paramref name="handle"/> (a program can read it), with
    /// its index in the shader-visible heap; null when the handle is not in that heap or the heap is not mirrored.
    /// </summary>
    internal static bool? References(nint handle, out uint index)
    {
        index = 0;
        var d3d12 = ShimContext.ActiveRuntime?.D3D12X;
        var heap = d3d12?.DescriptorHeaps.Views;

        if (d3d12 is null || heap is null || !heap.Mirrored || d3d12.Bindings.Window.ViewHeap == 0)
        {
            return null;
        }

        nint start = Binding.DesktopCalls.HeapCpuStart(d3d12.Bindings.Window.ViewHeap);
        ulong offset = (ulong)(handle - start);

        if (handle < start || offset / heap.Increment >= Binding.DescriptorWindow.MaxViews)
        {
            return null;
        }

        index = (uint)(offset / heap.Increment);

        return d3d12.Bindings.Window.Records.Referenced(index);
    }
}
