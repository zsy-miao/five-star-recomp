// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Loader.Shims.D3D12X.Resources;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Device slot 71: a buffer UAV without a resource object, (D3D12_RESOURCE_DESC, 64-byte view desc, CPU handle). The
/// view desc is the desktop UAV desc with the console GPU address of the first element at +0x28; the game builds it at
/// 0x14511F160 and 0x140A71DE0 with first element 0, elements = bytes / stride (1 when it has no element size), raw for
/// R32_TYPELESS without a stride, and the handle of the context's own view heap (filled at 0x141C744F0). One per
/// compute output the game binds by address, about nine a frame. The view goes to the desktop buffer over that memory
/// and its record carries the address, as the UAV of a buffer object does. Every call ends in one
/// <see cref="AddressViewOutcome"/>, counted; the first <see cref="Logged"/> of each are logged.
/// </summary>
internal static unsafe class XboxAddressUnorderedViews
{
    public const int CreateUnorderedAccessViewAtAddressSlot = 71;

    /// <summary>ID3D12Device::CreateUnorderedAccessView (d3d12.h).</summary>
    private const int DesktopCreateSlot = 19;

    /// <summary>Calls logged per outcome.</summary>
    private const int Logged = 8;

    /// <summary>Calls before the first line of totals; then one at every power of two.</summary>
    private const long FirstSummary = 1024;

    private static readonly long[] Counts = new long[(int)AddressViewOutcome.Count];

    /// <summary><c>--address-uavs</c>: what the slot does (<see cref="AddressViewMode"/>).</summary>
    public static AddressViewMode Mode { get; set; } = AddressViewMode.Bound;

    /// <summary>Views whose record carries the console address: compute writes through them reach game memory.</summary>
    public static long Based => Count(AddressViewOutcome.Based);

    /// <summary>Views written over the buffer whose record keeps the heap index.</summary>
    public static long Indexed => Count(AddressViewOutcome.Indexed);

    /// <summary>Calls whose handle lies in no heap the shim placed: nothing is written.</summary>
    public static long UnknownHeap => Count(AddressViewOutcome.UnknownHeap);

    /// <summary>Calls that got a null view, for every reason together.</summary>
    public static long Null => Total - Based - Indexed - UnknownHeap - Count(AddressViewOutcome.NoDescription) - Count(AddressViewOutcome.Off);

    /// <summary>Calls so far.</summary>
    public static long Total
    {
        get
        {
            long total = 0;

            for (int i = 0; i < Counts.Length; i++)
            {
                total += Interlocked.Read(ref Counts[i]);
            }

            return total;
        }
    }

    /// <summary>The calls by outcome, for a log line.</summary>
    public static string Summary
    {
        get
        {
            var parts = new List<string>();

            for (int i = 0; i < Counts.Length; i++)
            {
                long count = Interlocked.Read(ref Counts[i]);

                if (count != 0)
                {
                    parts.Add($"{(AddressViewOutcome)i} {count}");
                }
            }

            return $"UAVs at an address (device slot 71): {Total} calls: {string.Join(", ", parts)}";
        }
    }

    /// <summary>The calls that ended in <paramref name="outcome"/>.</summary>
    public static long Count(AddressViewOutcome outcome)
    {
        return Interlocked.Read(ref Counts[(int)outcome]);
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static void CreateUnorderedAccessViewAtAddress(XboxObject* self, void* resource, void* description, nint handle)
    {
        try
        {
            var view = (BufferViewDescription*)description;

            if (view == null)
            {
                Note(AddressViewOutcome.NoDescription, null, 0, handle, 0);

                return;
            }

            ulong address = *(ulong*)((byte*)description + AddressViewDescription.DesktopViewSize);

            if (Mode == AddressViewMode.Off)
            {
                Note(AddressViewOutcome.Off, view, address, handle, 0);

                return;
            }

            // A handle outside the heaps placed in title memory would reach the desktop as a pointer of the game's.
            if (D3D12X.DescriptorHeaps.Find(handle, out _) is null)
            {
                Note(AddressViewOutcome.UnknownHeap, view, address, handle, 0);

                return;
            }

            nint inner = self->Inner;
            var create = (delegate* unmanaged<nint, nint, nint, void*, nint, void>)ComObject.Slot(inner, DesktopCreateSlot);
            byte* copy = stackalloc byte[BufferViewDescription.Size];
            var outcome = Fit(view, address, copy, out nint desktop, out void* fitted);

            if (outcome != AddressViewOutcome.Based)
            {
                WriteNull(create, inner, handle);
                Note(outcome, view, address, handle, desktop);

                return;
            }

            Note(Write(create, inner, view, fitted, address, desktop, handle), view, address, handle, desktop);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "XboxAddressUnorderedViews.CreateUnorderedAccessViewAtAddress");
        }
    }

    /// <summary>The mode <c>--address-uavs</c> names: "null", "off", anything else bound.</summary>
    public static AddressViewMode ParseMode(string text)
    {
        return text switch
        {
            "off" => AddressViewMode.Off,
            "null" => AddressViewMode.Null,
            _ => AddressViewMode.Bound,
        };
    }

    /// <summary>
    /// Writes the fitted view over <paramref name="desktop"/> with its record: based when the address table gives the
    /// base to this buffer, else indexed and raw (<see cref="RawBufferViews"/>), or null when no raw view covers it.
    /// </summary>
    [HotPath]
    private static AddressViewOutcome Write(delegate* unmanaged<nint, nint, nint, void*, nint, void> create, nint inner, BufferViewDescription* view, void* fitted, ulong address, nint desktop, nint handle)
    {
        var record = BufferRecords.Based(BufferRecords.UnorderedAccess(view), address, 0, desktop, ViewKind.UnorderedAccess);
        byte* raw = stackalloc byte[BufferViewDescription.Size];
        fitted = RawBufferViews.View(fitted, raw, true, record, ref desktop);

        if (desktop == 0)
        {
            WriteNull(create, inner, handle);

            return AddressViewOutcome.NoRawView;
        }

        nint destination = D3D12X.DescriptorHeaps.Destination(handle, record);
        create(inner, desktop, 0, fitted, destination);
        D3D12X.DrawTrace?.UnorderedAccessView(desktop, destination);

        if (record.Base != 0)
        {
            return AddressViewOutcome.Based;
        }

        return AddressViewOutcome.Indexed;
    }

    /// <summary>
    /// The desktop buffer and desc for the view, <see cref="AddressViewOutcome.Based"/> when there is one to write: a
    /// buffer view with elements, over a buffer that takes UAVs, inside it after the fit.
    /// </summary>
    [HotPath]
    private static AddressViewOutcome Fit(BufferViewDescription* view, ulong address, byte* copy, out nint desktop, out void* fitted)
    {
        desktop = 0;
        fitted = view;

        if (view->Dimension != BufferViewDescription.BufferDimension)
        {
            return AddressViewOutcome.NotBuffer;
        }

        if (view->UavElements == 0)
        {
            return AddressViewOutcome.NoElements;
        }

        if (Mode == AddressViewMode.Null)
        {
            return AddressViewOutcome.Nulled;
        }

        desktop = BufferViewRanges.UnorderedAt(address, view, copy, out fitted);

        if (desktop == 0)
        {
            return AddressViewOutcome.NoBuffer;
        }

        // The buffer over memory the console GPU may not write was made without unordered access: a UAV of it removes the device.
        if (!TargetViewDescriptions.TakesUnorderedAccess(desktop, out var desc) || (desc.Flags & DesktopCalls.UnorderedAccessFlag) == 0)
        {
            return AddressViewOutcome.NotWritable;
        }

        var placed = (BufferViewDescription*)fitted;
        uint element = BufferViewRanges.ElementBytes((byte*)placed, unordered: true);

        if (placed->UavElements == 0 || element == 0)
        {
            return AddressViewOutcome.ClippedAway;
        }

        if ((placed->UavFirstElement + placed->UavElements) * element > desc.Width)
        {
            return AddressViewOutcome.PastBuffer;
        }

        return AddressViewOutcome.Based;
    }

    /// <summary>A null raw UAV at the handle, its record without fields: programs read 0 there and their writes are dropped.</summary>
    [HotPath]
    private static void WriteNull(delegate* unmanaged<nint, nint, nint, void*, nint, void> create, nint inner, nint handle)
    {
        var none = BufferViewDescription.RawUnorderedAccess(0);
        nint destination = D3D12X.DescriptorHeaps.Destination(handle);
        create(inner, 0, 0, &none, destination);
        D3D12X.DrawTrace?.UnorderedAccessView(0, destination);
    }

    /// <summary>Counts the call; the first <see cref="Logged"/> of an outcome are logged, and the totals at every power of two.</summary>
    [HotPath]
    private static void Note(AddressViewOutcome outcome, BufferViewDescription* view, ulong address, nint handle, nint desktop)
    {
        long count = Interlocked.Increment(ref Counts[(int)outcome]);

        if (count <= Logged)
        {
            Log(outcome, count, view, address, handle, desktop);
        }

        long total = Total;

        if (total >= FirstSummary && (total & (total - 1)) == 0)
        {
            LogSummary(total);
        }
    }

    private static void Log(AddressViewOutcome outcome, long count, BufferViewDescription* view, ulong address, nint handle, nint desktop)
    {
        string desc = "no desc";

        if (view != null)
        {
            desc = $"format {view->Format}, dimension {view->Dimension}, first element {view->UavFirstElement}, {view->UavElements} elements, stride {view->UavStride}, flags 0x{view->UavFlags:x}";
        }

        string heap = "no heap of the game's";

        if (D3D12X.DescriptorHeaps.Find(handle, out uint index) is not null)
        {
            heap = $"descriptor {index} of its heap";
        }

        D3D12X.Warnings.Warn(
            $"slot71-{outcome}-{count}",
            $"[d3d12_xs] ID3D12Device.X::Slot71: a UAV at 0x{address:x} ({desc}) for handle 0x{handle:x} ({heap}), desktop buffer 0x{desktop:x}: {outcome} (#{count})");
    }

    private static void LogSummary(long total)
    {
        D3D12X.Warnings.Warn($"slot71-total-{total}", $"[d3d12_xs] {Summary}");
    }

    private static XboxDeviceFactory D3D12X => ShimContext.Runtime.D3D12X;
}
