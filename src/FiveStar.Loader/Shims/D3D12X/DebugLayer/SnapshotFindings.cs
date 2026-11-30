// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// What <c>--snapshot-self-check</c> found (<see cref="SnapshotSelfCheck"/>): the first findings of each kind logged in
/// full, then totals per copy and pipeline, logged for each present once it is a few presents old and given in the
/// sample line.
/// </summary>
internal static class SnapshotFindings
{
    private const int LoggedInFull = 12;
    private const int TopPipelines = 4;
    private const long PresentsHeld = 3;

    private static readonly ConcurrentDictionary<(SnapshotCopy Copy, nint Pipeline), long> Totals = new();
    private static readonly ConcurrentDictionary<long, ConcurrentDictionary<(SnapshotCopy Copy, nint Pipeline), long>> Presents = new();
    private static readonly long[] Logged = new long[Enum.GetValues<SnapshotCopy>().Length];

    /// <summary>Where the lines go; the loader's log when null (tests read them).</summary>
    public static Action<string>? Sink { get; set; }

    /// <summary>Findings are only counted, for the stability report: no line is logged (the check as it runs by default).</summary>
    public static bool Quiet { get; set; }

    /// <summary>Whether a finding of <paramref name="copy"/> is still logged in full: its text is only made then.</summary>
    public static bool Detailed(SnapshotCopy copy)
    {
        return !Quiet && Interlocked.Read(ref Logged[(int)copy]) < LoggedInFull;
    }

    /// <summary>The total of <paramref name="copy"/> over every pipeline so far.</summary>
    public static long Total(SnapshotCopy copy)
    {
        return Totals.Where(entry => entry.Key.Copy == copy).Sum(entry => entry.Value);
    }

    /// <summary>Counts <paramref name="count"/> differences of <paramref name="copy"/> at <paramref name="place"/>.</summary>
    public static void Add(SnapshotCopy copy, SnapshotPlace place, long count)
    {
        var key = (copy, place.Pipeline);
        Totals.AddOrUpdate(key, count, (_, total) => total + count);
        Presents.GetOrAdd(place.Present, static _ => new()).AddOrUpdate(key, count, (_, total) => total + count);
    }

    /// <summary>One finding in full, while <see cref="Detailed"/>.</summary>
    public static void Log(SnapshotCopy copy, SnapshotPlace place, int queue, string what)
    {
        if (!Quiet && Interlocked.Increment(ref Logged[(int)copy]) <= LoggedInFull)
        {
            Write($"[self-check] present {place.Present} queue #{queue} list 0x{place.List:x} op {place.Operation} {QueueProgress.PipelineName(place.Pipeline)}: {Name(copy)}: {what}");
        }
    }

    /// <summary>Logs the totals of the presents more than a few before <paramref name="present"/>, each once.</summary>
    public static void Report(long present)
    {
        foreach (long old in Presents.Keys.Where(key => key < present - PresentsHeld).Order().ToList())
        {
            if (Presents.TryRemove(old, out var counts) && !Quiet)
            {
                Write($"[self-check] present {old}: {Describe(counts)}");
            }
        }
    }

    /// <summary>"; [self-check] ..." with the totals so far, for the sample line.</summary>
    public static string Summary(long operations, long sampled)
    {
        string found = Totals.IsEmpty ? "nothing differed" : Describe(Totals);

        string ring = ShimContext.Runtime.D3D12X.DescriptorHeaps.ViewRing?.Summary ?? "no descriptor ring";

        return string.Create(CultureInfo.InvariantCulture, $"; [self-check] {sampled} of {operations} draws, dispatches and indirect executions checked: {found}{IndirectRefusals.Summary}; {ring}");
    }

    /// <summary>Forgets everything (tests).</summary>
    public static void Clear()
    {
        Totals.Clear();
        Presents.Clear();
        Array.Clear(Logged);
    }

    /// <summary>"copy N (pipeline xN, ...)" per copy, the pipelines with the most first.</summary>
    private static string Describe(IEnumerable<KeyValuePair<(SnapshotCopy Copy, nint Pipeline), long>> counts)
    {
        var text = new StringBuilder();

        foreach (var copy in counts.GroupBy(entry => entry.Key.Copy).OrderBy(group => group.Key))
        {
            var top = copy.OrderByDescending(entry => entry.Value).Take(TopPipelines)
                .Select(entry => string.Create(CultureInfo.InvariantCulture, $"{QueueProgress.PipelineName(entry.Key.Pipeline)} x{entry.Value}"));

            if (text.Length > 0)
            {
                text.Append("; ");
            }

            text.Append(CultureInfo.InvariantCulture, $"{Name(copy.Key)} {copy.Sum(entry => entry.Value)} in {copy.Count()} pipelines ({string.Join(", ", top)})");
        }

        return text.ToString();
    }

    private static void Write(string line)
    {
        var sink = Sink;

        if (sink is not null)
        {
            sink(line);

            return;
        }

        ShimContext.Runtime.Log.Warn(line);
    }

    private static string Name(SnapshotCopy copy)
    {
        return copy switch
        {
            SnapshotCopy.TableRecords => "table records stale in the window at the draw",
            SnapshotCopy.RecordsPastReach => "records past the programs' reach stale at the draw",
            SnapshotCopy.RecordsAtConstant => "records at a root constant's offset stale at the draw",
            SnapshotCopy.RecordsAtTablePointers => "records at heap offsets held in table data stale at the draw",
            SnapshotCopy.RecordsAtTablePointersAtSubmission => "records at heap offsets held in table data stale at submission",
            SnapshotCopy.RingSlotRecycled => "records naming a ring descriptor handed out again, at the draw",
            SnapshotCopy.RingSlotRecycledAtSubmission => "records naming a ring descriptor handed out again, at submission",
            SnapshotCopy.TableRecordsAtSubmission => "table records stale in the window at submission",
            SnapshotCopy.RecordsPastReachAtSubmission => "records past the programs' reach stale at submission",
            SnapshotCopy.RecordsAtConstantAtSubmission => "records at a root constant's offset stale at submission",
            SnapshotCopy.UserDataAtDraw => "user-data block differs from the registers at the draw",
            SnapshotCopy.UserDataAtSubmission => "user-data block written over before submission",
            SnapshotCopy.RingDistance => "user-data ring moved past half its blocks before submission",
            SnapshotCopy.RecordingRunAgain => "recording submitted again without a Reset",
            SnapshotCopy.AddressUnmapped => "address without a map page at the draw",
            SnapshotCopy.AddressUnmappedAtSubmission => "address without a map page at submission",
            SnapshotCopy.AddressMoved => "address maps elsewhere at submission",
            SnapshotCopy.ArgumentsMoved => "indirect arguments resolve elsewhere at submission",
            SnapshotCopy.BudgetRefused => "indirect records run empty by the work budget",
            _ => "indirect records run empty by a size cap",
        };
    }
}
