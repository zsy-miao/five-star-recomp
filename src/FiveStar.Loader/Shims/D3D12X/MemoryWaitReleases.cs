// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The sample line's memory-wait part: the waits <see cref="MemoryWaits"/> let go before memory held, by
/// <see cref="WaitRelease"/>, with the pipelines of the waiting lists (each list's last pipeline), and the waits not kept
/// at all. A reader that runs before its writer on another queue reads stale or half-written memory, so these name the
/// work that ran out of the game's order.
/// </summary>
internal static class MemoryWaitReleases
{
    private const int Shown = 12;

    private static readonly long[] Released = new long[Enum.GetValues<WaitRelease>().Length];
    private static readonly ConcurrentDictionary<(nint Pipeline, WaitRelease Reason), long> ByPipeline = new();
    private static long _throttleYields;
    private static long _latencyYields;
    private static long _spareAllocators;
    private static long _unreadable;
    private static long _notKept;
    private static long _keptForWriter;
    private static long _metPastPresent;

    /// <summary>A wait released unmet for <paramref name="reason"/>; <paramref name="pipeline"/> is its list's last pipeline (0 for none).</summary>
    public static void Unmet(WaitRelease reason, nint pipeline)
    {
        Interlocked.Increment(ref Released[(int)reason]);

        if (pipeline != 0)
        {
            ByPipeline.AddOrUpdate((pipeline, reason), 1, (_, count) => count + 1);
        }
    }

    /// <summary>The present throttle stopped waiting for work behind a wait whose writer is not submitted (<see cref="MemoryWaits.Starves"/>).</summary>
    public static void ThrottleGaveWay() => Interlocked.Increment(ref _throttleYields);

    /// <summary>The swap chain's latency wait stopped for the same reason.</summary>
    public static void LatencyGaveWay() => Interlocked.Increment(ref _latencyYields);

    /// <summary>The present recorder took another allocator instead of waiting for a back buffer's last copy.</summary>
    public static void SpareAllocator() => Interlocked.Increment(ref _spareAllocators);

    /// <summary>The waits released before memory held, by every path: 0 when the game's order was kept.</summary>
    public static long ReleasedUnmet
    {
        get
        {
            long unmet = 0;

            for (int i = 0; i < Released.Length; i++)
            {
                unmet += Interlocked.Read(ref Released[i]);
            }

            return unmet;
        }
    }

    /// <summary>A wait on memory the CPU cannot read (not mapped, not game memory), not waited for.</summary>
    public static void Unreadable() => Interlocked.Increment(ref _unreadable);

    /// <summary>A wait its list could not hold (no split possible, or no room), not waited for.</summary>
    public static void NotKept() => Interlocked.Increment(ref _notKept);

    /// <summary>A wait held past a present (instead of released there) was met.</summary>
    public static void MetPastPresent() => Interlocked.Increment(ref _metPastPresent);

    /// <summary>A release left a wait held because its writer was already submitted.</summary>
    public static void KeptForWriter() => Interlocked.Increment(ref _keptForWriter);

    /// <summary>The waits not waited for so far: unreadable, not kept (<see cref="Diagnostics.StabilitySources"/>).</summary>
    public static (long Unreadable, long NotKept) NotWaitedFor => (Interlocked.Read(ref _unreadable), Interlocked.Read(ref _notKept));

    /// <summary>The waits released unmet for <paramref name="reason"/> so far.</summary>
    public static long ReleasedBy(WaitRelease reason) => Read(reason);

    public static string Summary
    {
        get
        {
            var counts = MemoryWaits.Counts;
            var watched = MemoryWaits.Watched;
            var text = new StringBuilder();

            text.Append(CultureInfo.InvariantCulture, $"memory waits: {counts.Recorded} recorded, {counts.Held} met at submission, {counts.Deferred} watched in memory ({watched.Tickets} tickets signalled, {watched.Milliseconds} ms from submission to Signal summed), {MemoryWaits.OrderedByFence} ordered after their writer's submission; released unmet: ");
            text.Append(CultureInfo.InvariantCulture, $"{Read(WaitRelease.Present)} past a present once submissions stopped, {Read(WaitRelease.PresentHold)} after {MemoryWaits.PresentHoldMilliseconds} ms past a present, {Interlocked.Read(ref _metPastPresent)} met past a present, {Read(WaitRelease.Throttle)} by the throttle, {Read(WaitRelease.CpuBlock)} for a CPU block, {Read(WaitRelease.PresentBlock)} for the present recorder,{Read(WaitRelease.Timeout)} by the timeout; {Interlocked.Read(ref _keptForWriter)} releases kept for a submitted writer; ");
            text.Append(CultureInfo.InvariantCulture, $"not waited for: {Interlocked.Read(ref _unreadable)} unreadable, {Interlocked.Read(ref _notKept)} not kept ({MemoryWaits.OwnWritesUnknown} kept after an own write of unknown value); ");
            text.Append(CultureInfo.InvariantCulture, $"blocks of ours that gave way to a wait: {Interlocked.Read(ref _throttleYields)} throttle, {Interlocked.Read(ref _latencyYields)} swap chain latency, {Interlocked.Read(ref _spareAllocators)} present allocators taken; {MemoryWaitTable.Summary}");

            var top = ByPipeline.ToArray().OrderByDescending(pair => pair.Value).Take(Shown).ToArray();

            if (top.Length != 0)
            {
                text.Append(" (released unmet, by waiting list: ");
                text.AppendJoin(", ", top.Select(pair => string.Create(CultureInfo.InvariantCulture, $"{QueueProgress.PipelineName(pair.Key.Pipeline)} ({pair.Key.Reason}) x{pair.Value}")));
                text.Append(')');
            }

            return text.ToString();
        }
    }

    private static long Read(WaitRelease reason) => Interlocked.Read(ref Released[(int)reason]);
}
