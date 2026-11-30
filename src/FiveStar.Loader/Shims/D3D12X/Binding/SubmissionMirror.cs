// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// On by default (<c>--no-mirror-at-submission</c> turns it off): the tables a recording's draws and dispatches read are
/// mirrored into the window again when the recording is submitted. The game fills some tables after it recorded the
/// work that reads them (the pre-skinned meshlet culling's records 5 to 41 held other values at submission than at the
/// dispatch in w980 and w981, <c>--snapshot-self-check</c>), which the console GPU reads at execution and the mirror
/// made at the bind or the draw misses. Each work notes the records of its bind point's tables, as far as their binds
/// and the programs' reach mirror them; a list keeps each range once. Over w985's 1,638 presents 3.6 million ranges
/// took 0.5 s to mirror again and 0.8 s to note, and no record was left stale at submission.
/// </summary>
internal static unsafe class SubmissionMirror
{
    private const int IndexShift = 32;
    private const uint MergedSgprs = 8;

    private static readonly ConcurrentDictionary<nint, HashSet<ulong>> Ranges = new();

    /// <summary>With <c>--table-census</c>: the pipeline of the last work that noted each range (<see cref="TableRewrites"/>).</summary>
    private static readonly ConcurrentDictionary<nint, ConcurrentDictionary<ulong, nint>> RangePipelines = new();
    private static long _mirrored;
    private static long _noteTicks;
    private static long _mirrorTicks;

    /// <summary>Whether the tables are mirrored again (the host sets it; off in tests that do not ask for it).</summary>
    public static bool Enabled { get; set; }

    /// <summary>"; N table ranges mirrored again at submission" for the sample line; empty when off.</summary>
    public static string Summary
    {
        get
        {
            if (!Enabled)
            {
                return CopyLifetimes.Summary;
            }

            double noting = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _noteTicks)).TotalMilliseconds;
            double mirroring = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _mirrorTicks)).TotalMilliseconds;

            return string.Create(CultureInfo.InvariantCulture, $"; {Interlocked.Read(ref _mirrored)} table ranges mirrored again at submission in {mirroring:F0} ms, noted at the work in {noting:F0} ms{CopyLifetimes.Summary}");
        }
    }

    /// <summary>A new recording of <paramref name="self"/>: its ranges go.</summary>
    public static void Reset(XboxObject* self)
    {
        if (Ranges.TryGetValue((nint)self, out var ranges))
        {
            lock (ranges)
            {
                ranges.Clear();
            }
        }

        if (RangePipelines.TryGetValue((nint)self, out var pipelines))
        {
            pipelines.Clear();
        }
    }

    /// <summary>Before a draw, dispatch or ExecuteIndirect of <paramref name="self"/>: the tables of its bind point are noted.</summary>
    public static void Work(XboxObject* self, bool compute)
    {
        var bindings = CommandListBindings.Of(self);
        RootLayout* layout = compute ? bindings->ComputeLayout : bindings->GraphicsLayout;

        if (layout == null)
        {
            return;
        }

        long started = Stopwatch.GetTimestamp();
        uint* data = compute ? bindings->Compute : bindings->Graphics;
        uint first = compute ? UserData.ComputeBase : UserData.GraphicsBase;
        var reach = TableReaches.AllOf(RectangleListState.Of(self)->Pipeline);
        var ranges = Ranges.GetOrAdd((nint)self, static _ => []);

        for (uint parameter = 0; parameter < (uint)layout->Count; parameter++)
        {
            uint sgpr = first + layout->Offsets[parameter];
            uint pointer = sgpr < CommandListBindings.UserDataDwords ? data[sgpr] : DescriptorWindow.NullTableBase;

            if (layout->Kinds[parameter] != (byte)RootParameterKind.Table || pointer >= DescriptorWindow.NullTableBase || pointer % DescriptorWindow.ViewRecordBytes != 0)
            {
                continue;
            }

            ulong range = ((ulong)(pointer / DescriptorWindow.ViewRecordBytes) << IndexShift) | Records(reach, sgpr, compute, layout->Extents[parameter]);

            lock (ranges)
            {
                ranges.Add(range);
            }

            if (TableRewrites.Enabled)
            {
                RangePipelines.GetOrAdd((nint)self, static _ => new())[range] = RectangleListState.Of(self)->Pipeline;
            }
        }

        Interlocked.Add(ref _noteTicks, Stopwatch.GetTimestamp() - started);
    }

    /// <summary>
    /// <paramref name="list"/> (a wrapper) is about to be submitted as part of submission <paramref name="epoch"/>
    /// (<see cref="SubmissionEpochs"/>): its ranges are mirrored as title memory holds them now, and the ring descriptors
    /// their records name are kept until that submission has finished.
    /// </summary>
    public static void Submitted(nint list, ulong epoch)
    {
        var heaps = ShimContext.Runtime.D3D12X.DescriptorHeaps;

        if (!Ranges.TryGetValue(list, out var ranges))
        {
            return;
        }

        long started = Stopwatch.GetTimestamp();

        lock (ranges)
        {
            foreach (ulong range in ranges)
            {
                nint pipeline = 0;

                if (TableRewrites.Enabled && RangePipelines.TryGetValue(list, out var pipelines))
                {
                    pipeline = pipelines.GetValueOrDefault(range);
                }

                heaps.MirrorTable((uint)(range >> IndexShift) * DescriptorWindow.ViewRecordBytes, (uint)range, epoch, pipeline);
            }

            Interlocked.Add(ref _mirrored, ranges.Count);
        }

        Interlocked.Add(ref _mirrorTicks, Stopwatch.GetTimestamp() - started);
    }

    /// <summary>The records of a table its bind mirrored, or the most its programs reach through that SGPR (a mesh program reads eight lower).</summary>
    private static uint Records(TableReachEntry[] reach, uint sgpr, bool compute, uint extent)
    {
        uint records = DescriptorWindow.MirroredRecords(extent);

        foreach (var entry in reach)
        {
            if (entry.Sgpr == sgpr || (!compute && entry.Sgpr + MergedSgprs == sgpr))
            {
                records = Math.Max(records, entry.Records);
            }
        }

        return Math.Min(records, DescriptorWindow.MaxTableRecords);
    }
}
