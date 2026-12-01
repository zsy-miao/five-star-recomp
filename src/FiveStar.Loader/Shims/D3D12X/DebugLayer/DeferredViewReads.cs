// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Loader.Shims.D3D12X.Resources;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// With <c>--trace-views</c>: which draws and dispatches read a view while it is deferred, a null view standing for
/// memory not mapped when the game made it (<see cref="DeferredTextureViews"/>). Before each work its pipeline's tables
/// are looked through (the records the window marks, <see cref="WindowRecordIndices"/>) and, for a deferred-shading
/// draw, the views its material names (<see cref="MaterialViewTrace"/>). Each pipeline's first reads of a view are
/// logged, and the view keeps the present of its last read for the summary. CPU only.
/// </summary>
internal static unsafe class DeferredViewReads
{
    /// <summary>Views logged per pipeline; the rest are only counted.</summary>
    private const int LoggedPerPipeline = 8;

    /// <summary>Pipelines named in the summary.</summary>
    private const int SummaryPipelines = 6;

    /// <summary>Presents a read counts as recent for.</summary>
    public const long RecentPresents = 60;

    /// <summary>The G-buffer programs whose material views <see cref="MaterialViewTrace"/> knows how to find.</summary>
    private const string MaterialPrograms = "Deferred";

    private static readonly ConcurrentDictionary<(nint Pipeline, long Sequence), byte> Seen = new();
    private static readonly ConcurrentDictionary<nint, int> Views = new();
    private static readonly ConcurrentDictionary<nint, bool> Materials = new();

    /// <summary>Before work of <paramref name="list"/>: the deferred views its pipeline can read are noted.</summary>
    public static void Before(XboxObject* list, bool compute)
    {
        var d3d12 = ShimContext.Runtime.D3D12X;
        var deferred = d3d12.Textures.Views.Deferred;
        var heap = d3d12.DescriptorHeaps.Views;
        nint pipeline = ListActivity.Of(list)->Pipeline;

        if (deferred.Count == 0 || heap is null || pipeline == 0 || d3d12.Bindings.Window.ViewHeap == 0)
        {
            return;
        }

        var bindings = CommandListBindings.Of(list);
        uint* data = compute ? bindings->Compute : bindings->Graphics;
        var records = d3d12.Bindings.Window.Records;
        nint start = DesktopCalls.HeapCpuStart(d3d12.Bindings.Window.ViewHeap);

        foreach (var entry in TableReaches.AllOf(RectangleListState.Of(list)->Pipeline))
        {
            if (entry.Sgpr >= CommandListBindings.UserDataDwords || data[entry.Sgpr] % DescriptorWindow.ViewRecordBytes != 0)
            {
                continue;
            }

            uint first = data[entry.Sgpr] / DescriptorWindow.ViewRecordBytes;
            uint end = WindowRecordIndices.End(first, entry.Records, uint.MaxValue);

            for (uint slot = records.NextMarked(first, end); slot < end; slot = records.NextMarked(slot + 1, end))
            {
                Check(deferred, records, start, heap.Increment, slot, pipeline, "a table");
            }
        }

        if (!compute && Materials.GetOrAdd(pipeline, static key => QueueProgress.PipelineName(key).Contains(MaterialPrograms, StringComparison.OrdinalIgnoreCase)))
        {
            Material(deferred, records, start, heap, data, pipeline);
        }
    }

    /// <summary>The views a deferred-shading draw's material names (<see cref="MaterialViewTrace.Slots"/>).</summary>
    private static void Material(DeferredTextureViews deferred, WindowRecordIndices records, nint start, ShaderVisibleHeap heap, uint* data, nint pipeline)
    {
        uint* slots = stackalloc uint[MaterialViewTrace.Indices];
        int count = MaterialViewTrace.Slots(heap, data, slots);

        for (int i = 0; i < count; i++)
        {
            if (slots[i] < WindowRecordIndices.Slots)
            {
                Check(deferred, records, start, heap.Increment, slots[i], pipeline, "its material");
            }
        }
    }

    private static void Check(DeferredTextureViews deferred, WindowRecordIndices records, nint start, uint increment, uint slot, nint pipeline, string how)
    {
        uint? index = records.HeapIndex(slot);

        if (index is null)
        {
            return;
        }

        var view = deferred.At(start + (nint)((ulong)index.Value * increment));

        if (view is null)
        {
            return;
        }

        var runtime = ShimContext.Runtime;
        long present = runtime.D3D12X.Presenter.Presents;
        Volatile.Write(ref view.ReadPresent, present);

        if (!Seen.TryAdd((pipeline, view.Sequence), 0) || Views.AddOrUpdate(pipeline, 1, static (_, count) => count + 1) > LoggedPerPipeline)
        {
            return;
        }

        string mapped = view.MappedPresent < 0 ? "no page under it mapped yet" : string.Create(CultureInfo.InvariantCulture, $"memory under it mapped since present {view.MappedPresent}");
        runtime.Log.Info(string.Create(CultureInfo.InvariantCulture, $"  [deferred view] #{view.Sequence} at 0x{view.Address:x}: read by {QueueProgress.PipelineName(pipeline)} through {how} (window record {slot}) at present {present} while it is a null view; {mapped}"));
    }

    /// <summary>"; read while null by: name (n views), ..." for the pipelines that read most deferred views; empty for none.</summary>
    public static string Summary
    {
        get
        {
            var most = Views.ToArray().OrderByDescending(entry => entry.Value).Take(SummaryPipelines).ToList();

            if (most.Count == 0)
            {
                return string.Empty;
            }

            return "; read while null by: " + string.Join(", ", most.Select(entry => string.Create(CultureInfo.InvariantCulture, $"{QueueProgress.PipelineName(entry.Key)} ({entry.Value} views)")));
        }
    }
}
