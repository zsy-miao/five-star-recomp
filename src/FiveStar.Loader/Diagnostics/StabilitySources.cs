// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Loader.Memory;
using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Loader.Shims.D3D12X.DebugLayer;

namespace FiveStar.Loader.Diagnostics;

/// <summary>
/// The rows of a loader's <see cref="StabilityReport"/>, each read from a counter its owner already keeps. A new
/// counter gets its row here, with one line.
/// </summary>
internal static class StabilitySources
{
    private const int Waits = 1;
    private const int Copies = 2;
    private const int Indirect = 3;
    private const int Pages = 4;
    private const int Unbound = 5;
    private const int Completions = 6;
    private const int Addresses = 7;
    private const int Rings = 8;
    private const int Skipped = 9;

    /// <summary>Stubs named in a row's detail.</summary>
    private const int StubsNamed = 6;

    /// <summary>What the name of an unbound D3D12.X slot's stub holds (<see cref="XboxObjects"/>).</summary>
    private const string SlotStub = ".X::Slot";

    private static readonly SnapshotCopy[] StaleRecords = [SnapshotCopy.TableRecordsAtSubmission, SnapshotCopy.RecordsAtConstantAtSubmission, SnapshotCopy.RecordsAtTablePointersAtSubmission];
    private static readonly SnapshotCopy[] StaleUserData = [SnapshotCopy.UserDataAtDraw, SnapshotCopy.UserDataAtSubmission];
    private static readonly SnapshotCopy[] MovedAddresses = [SnapshotCopy.AddressUnmappedAtSubmission, SnapshotCopy.AddressMoved, SnapshotCopy.ArgumentsMoved];

    /// <summary>A report with every row the loader counts today.</summary>
    public static StabilityReport Create(LoaderRuntime runtime)
    {
        var report = new StabilityReport();
        AddWaits(report);
        AddCopies(report);
        AddPages(report);

        AddUnbound(report, runtime);
        AddAddresses(report, runtime);
        AddSkipped(report, runtime);
        AddRings(report);

        return report;
    }

    /// <summary>I1: a wait released unmet or not waited for lets a reader run before its writer.</summary>
    private static void AddWaits(StabilityReport report)
    {
        report.Add(Waits, "released unmet past a present", true, () => MemoryWaitReleases.ReleasedBy(WaitRelease.Present));
        report.Add(Waits, "after the present hold", true, () => MemoryWaitReleases.ReleasedBy(WaitRelease.PresentHold));
        report.Add(Waits, "by the throttle", true, () => MemoryWaitReleases.ReleasedBy(WaitRelease.Throttle));
        report.Add(Waits, "for a CPU block", true, () => MemoryWaitReleases.ReleasedBy(WaitRelease.CpuBlock));
        report.Add(Waits, "for the present recorder", true, () => MemoryWaitReleases.ReleasedBy(WaitRelease.PresentBlock));
        report.Add(Waits, "by the timeout", true, () => MemoryWaitReleases.ReleasedBy(WaitRelease.Timeout));

        report.Add(Waits, "not waited for: unreadable", true, () => MemoryWaitReleases.NotWaitedFor.Unreadable);
        report.Add(Waits, "not kept", true, () => MemoryWaitReleases.NotWaitedFor.NotKept);
    }

    /// <summary>I2 and I3, counted by <c>--snapshot-self-check</c>: copies of ours the GPU reads stale, records the clamp emptied.</summary>
    private static void AddCopies(StabilityReport report)
    {
        report.Add(Copies, "table records", false, () => Found(StaleRecords));
        report.Add(Copies, "user data", false, () => Found(StaleUserData));
        report.Add(Copies, "ring distance", false, () => Found([SnapshotCopy.RingDistance]));
        report.Add(Copies, "recycled descriptors", false, () => Found([SnapshotCopy.RingSlotRecycledAtSubmission]));
        report.AddInformation(Copies, "constants refreshed at a submission", () => ConstantCopies.Rewritten);

        report.Add(Indirect, "emptied by the budget", true, () => Refused(SnapshotCopy.BudgetRefused));
        report.Add(Indirect, "by a size cap", false, () => Refused(SnapshotCopy.CapEmptied));
    }

    /// <summary>
    /// I4: a page left read-only without its guard bit ends the game on a write into its own heap; the sweep finds it.
    /// A hit on a page without its bit is also a page disarmed since the write, and a page the system refuses to
    /// protect is simply not guarded: both only inform.
    /// </summary>
    private static void AddPages(StabilityReport report)
    {
        report.Add(Pages, "read-only without a bit", true, new GuardSweep().Unmarked);
        report.Add(Pages, "guard hits lost", false, () => Guards(WriteGuards.Lost));
        report.AddInformation(Pages, "guard hits on a page without its bit", () => Guards(WriteGuards.Unguarded));
        report.AddInformation(Pages, "pages the system refused to protect", () => Guards(WriteGuards.Refused));
    }

    /// <summary>
    /// I5: calls that reached a stub and arguments not honoured. I6: the timestamps <see cref="BottomOfPipeWrites"/>
    /// takes from the CPU's clock, which the game sees before the GPU is done, and the writes it could not record.
    /// </summary>
    private static void AddUnbound(StabilityReport report, LoaderRuntime runtime)
    {
        report.Add(Unbound, "D3D12.X slots", true, () => Stubs(runtime, true).Sum(stub => (long)stub.Calls), () => Named(Stubs(runtime, true)));
        report.Add(Unbound, "other stubs", false, () => Stubs(runtime, false).Sum(stub => (long)stub.Calls), () => Named(Stubs(runtime, false)));

        report.Add(Unbound, "root arguments dropped", true, () => UserData.Dropped);
        report.Add(Unbound, "draws under a sample mask not honoured", false, NotHonoured);
        report.AddInformation(Unbound, "draws under a sample mask", () => QuadSampleMasks.MaskedDraws);
        report.AddInformation(Unbound, "left out by their mask", () => QuadSampleMasks.LeftOut);

        report.Add(Completions, "cpu timestamps", true, () => BottomOfPipeWrites.CpuTimestamps);
        report.Add(Completions, "bottom-of-pipe writes to an unknown address", true, () => BottomOfPipeWrites.UnknownAddress);
        report.Add(Completions, "dropped", true, () => BottomOfPipeWrites.Dropped);
    }

    /// <summary>I7: an address resolved at record time that names another frame when its reader runs.</summary>
    private static void AddAddresses(StabilityReport report, LoaderRuntime runtime)
    {
        report.Add(Addresses, "remaps under buffers", false, () => runtime.D3D12X.StalePages.Remapped);
        report.Add(Addresses, "held frames mapped again", false, () => runtime.D3D12X.StalePages.Reused);
        report.Add(Addresses, "cover misses", false, () => runtime.D3D12X.GameMemory.CoverMisses);
        report.Add(Addresses, "resolved elsewhere at submission", false, () => Found(MovedAddresses));
    }

    /// <summary>I9: work the game recorded that did not run.</summary>
    private static void AddSkipped(StabilityReport report, LoaderRuntime runtime)
    {
        report.Add(Skipped, "draws and dispatches for a stand-in", false, () => runtime.D3D12X.Pipelines?.StandIns.SkippedCounts.Work);
        report.Add(Skipped, "after a skipped one of their list", false, () => runtime.D3D12X.Pipelines?.StandIns.SkippedCounts.AfterChain);
        report.Add(Skipped, "writes of lost lists landed from the CPU", false, () => LostListWrites.Landed);
    }

    /// <summary>I8: a ring of ours handed out again before the GPU passed its last reader.</summary>
    private static void AddRings(StabilityReport report)
    {
        report.Add(Rings, "reused early", true, () => CopyLifetimes.ReusedEarly);
        report.Add(Rings, "upload allocations refused", false, () => UploadArena.Refused);
        report.Add(Rings, "submissions dropped unproven", false, () => SubmissionEpochs.Unproven);
    }

    /// <summary>The draws recorded under a sample mask while masks are not honoured (<c>--draw-all-quad-masks</c>).</summary>
    private static long? NotHonoured()
    {
        if (QuadSampleMasks.Honoured)
        {
            return 0;
        }

        return QuadSampleMasks.MaskedDraws;
    }

    /// <summary>The self-check's total over <paramref name="copies"/>; null while it is off.</summary>
    private static long? Found(SnapshotCopy[] copies)
    {
        if (!SnapshotSelfCheck.Enabled)
        {
            return null;
        }

        return copies.Sum(SnapshotFindings.Total);
    }

    /// <summary>The records the clamp ran empty, after reading the counters the GPU has settled; null while they are off.</summary>
    private static long? Refused(SnapshotCopy copy)
    {
        if (!IndirectRefusals.Enabled)
        {
            return null;
        }

        IndirectRefusals.Drain();

        return SnapshotFindings.Total(copy);
    }

    /// <summary>A write-guard count; null while no page is guarded.</summary>
    private static long? Guards(long count)
    {
        if (!WriteGuards.Enabled)
        {
            return null;
        }

        return count;
    }

    /// <summary>The called stubs that are unbound D3D12.X slots (<paramref name="slots"/>), or the others.</summary>
    private static List<(string Name, int Calls)> Stubs(LoaderRuntime runtime, bool slots)
    {
        return [.. runtime.Stubs.Called().Where(stub => stub.Name.Contains(SlotStub, StringComparison.Ordinal) == slots)];
    }

    /// <summary>"name xN, ..." of the most called, "+N more" past <see cref="StubsNamed"/>; null for none.</summary>
    private static string? Named(List<(string Name, int Calls)> stubs)
    {
        if (stubs.Count == 0)
        {
            return null;
        }

        string named = string.Join(", ", stubs.Take(StubsNamed).Select(stub => string.Create(CultureInfo.InvariantCulture, $"{stub.Name} x{stub.Calls}")));
        string more = stubs.Count > StubsNamed ? string.Create(CultureInfo.InvariantCulture, $", +{stubs.Count - StubsNamed} more") : string.Empty;

        return named + more;
    }
}
