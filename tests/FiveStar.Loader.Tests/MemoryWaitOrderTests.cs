// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Present;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// A memory wait holds until its write lands: which write a wait is waiting for, when a thread blocked in the shim
/// closes a cycle, and the present recorder's allocators, which keep a present from waiting on the CPU.
/// </summary>
public sealed unsafe class MemoryWaitOrderTests
{
    private const ulong Cell = 0x7e57_0000_2000;
    private const int GreaterEqual = MemoryComparison.GreaterEqual;

    [Fact]
    public void A_wait_for_this_frame_has_its_writer_submitted_though_the_next_frames_write_is_already_recorded()
    {
        var writer = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);
        var next = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);

        try
        {
            // Frame 0x587's writer is recorded: nothing is on a queue yet.
            MemoryWaitWriters.Wrote(writer, Cell, 0x587, sizeof(ulong));
            Assert.False(MemoryWaitWriters.Submitted(Cell, GreaterEqual, 0x587, ulong.MaxValue, out _));

            // It is submitted, and the next frame's writer is recorded on another list before it runs.
            ListMemoryWaits.Of(writer)->SubmittedAt = Stopwatch.GetTimestamp();
            MemoryWaitWriters.Wrote(next, Cell, 0x588, sizeof(ulong));

            Assert.True(MemoryWaitWriters.Submitted(Cell, GreaterEqual, 0x587, ulong.MaxValue, out nint list));
            Assert.Equal((nint)writer, list);
            Assert.False(MemoryWaitWriters.Submitted(Cell, GreaterEqual, 0x588, ulong.MaxValue, out _));

            // The last recorded writer is still the one a list's own write is compared with.
            Assert.True(MemoryWaitWriters.LastWrite((nint)next, Cell, out ulong value, out int bytes));
            Assert.Equal((0x588ul, sizeof(ulong)), (value, bytes));
            Assert.False(MemoryWaitWriters.LastWrite((nint)writer, Cell, out _, out _));
        }
        finally
        {
            NativeMemory.Free(writer);
            NativeMemory.Free(next);
        }
    }

    [Fact]
    public void A_recording_that_was_submitted_stays_submitted_when_its_list_records_again_and_one_that_was_not_is_forgotten()
    {
        const nint List = 0x1000;
        var history = new WriterHistory();

        // Recorded at 10, the list submitted at 20, recorded again at 30: the first write ran, the second has not.
        history.Add(List, at: 10, value: 5, bytes: 8, listSubmittedAt: 0);
        history.Add(List, at: 30, value: 6, bytes: 8, listSubmittedAt: 20);
        var entries = history.Entries();
        Assert.Equal(2, entries.Length);
        Assert.True(entries[0].Submitted);
        Assert.False(entries[1].Submitted);

        // Recorded again at 40 without a submission since 30: the write of 30 never ran.
        history.Add(List, at: 40, value: 7, bytes: 8, listSubmittedAt: 20);
        entries = history.Entries();
        Assert.Equal([5ul, 7ul], entries.Select(entry => entry.Value));
        Assert.True(history.Last(out var last));
        Assert.Equal(7ul, last.Value);
    }

    [Fact]
    public void The_history_keeps_the_newest_writes_of_a_cell()
    {
        var history = new WriterHistory();
        Assert.False(history.Last(out _));

        for (int i = 0; i < WriterHistory.Capacity + 2; i++)
        {
            history.Add(0x1000 + i, at: i, value: (ulong)i, bytes: 8, listSubmittedAt: 0);
        }

        Assert.Equal([2ul, 3ul, 4ul, 5ul], history.Entries().Select(entry => entry.Value));
    }

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(false, 0, false)]
    [InlineData(false, 249, false)]
    [InlineData(false, 250, true)]
    public void A_blocked_thread_closes_a_cycle_when_it_submitted_last_or_nothing_was_submitted_for_the_idle_limit(bool submittedLast, long idle, bool cycle)
    {
        Assert.Equal(cycle, MemoryWaits.Cycle(submittedLast, idle, MemoryWaits.DefaultPresentIdleMilliseconds));
    }

    [Fact]
    public void Waits_are_held_by_default_and_released_by_time_only_when_asked()
    {
        Assert.False(new FiveStar.Loader.Host.CommandLineParser([]).Parse().ReleaseWaits);
        Assert.True(new FiveStar.Loader.Host.CommandLineParser(["--release-waits"]).Parse().ReleaseWaits);
        Assert.False(MemoryWaits.Heuristic);

        // The releases by place are off: a present, the present recorder and a CPU block release nothing.
        Assert.Equal(0, MemoryWaits.ReleaseAll(WaitRelease.Present));
        Assert.Equal(0, MemoryWaits.ReleaseBehind(0x1234));
        Assert.Equal(0, MemoryWaits.ReleaseOn(0x1234));
    }

    [Fact]
    public void A_wait_is_ordered_after_the_first_submission_that_writes_its_value_and_holds_no_wait_of_its_own()
    {
        const ulong Own = Cell + 0x200;
        const nint Fence = 0x7e57_4000;
        var early = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);
        var waiting = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);
        var late = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);

        try
        {
            // Three lists write the cell: frame 5, frame 6 from a list that also waits, and frame 7.
            MemoryWaitWriters.Wrote(early, Own, 5, sizeof(ulong));
            MemoryWaitWriters.Wrote(waiting, Own, 6, sizeof(ulong));
            MemoryWaitWriters.Wrote(late, Own, 7, sizeof(ulong));
            Assert.True(ListMemoryWaits.Of(waiting)->Record(Own + 8, sizeof(ulong), GreaterEqual, 1, ulong.MaxValue, 0, 1));

            // Nothing is submitted: no submission to wait for.
            Assert.False(MemoryWaitWriters.Ran(Own, GreaterEqual, 5, ulong.MaxValue, out _));

            Submit(early, Fence, 10);
            Submit(waiting, Fence, 11);
            Submit(late, Fence + 8, 3);

            // Frame 5's reader waits for the first submission; frame 6's skips the one that waits itself.
            Assert.True(MemoryWaitWriters.Ran(Own, GreaterEqual, 5, ulong.MaxValue, out var run));
            Assert.Equal((Fence, 10ul, (nint)early), (run.Fence, run.FenceValue, run.List));
            Assert.True(MemoryWaitWriters.Ran(Own, GreaterEqual, 6, ulong.MaxValue, out run));
            Assert.Equal((Fence + 8, 3ul, (nint)late), (run.Fence, run.FenceValue, run.List));
            Assert.False(MemoryWaitWriters.Ran(Own, GreaterEqual, 8, ulong.MaxValue, out _));

            // A write recorded after the submission is not on the queue: the stamp does not reach it.
            MemoryWaitWriters.Wrote(early, Own, 9, sizeof(ulong));
            Assert.False(MemoryWaitWriters.Ran(Own, GreaterEqual, 9, ulong.MaxValue, out _));
            Assert.False(new FiveStar.Loader.Host.CommandLineParser([]).Parse().WatchAllWaits);
            Assert.True(new FiveStar.Loader.Host.CommandLineParser(["--watch-all-waits"]).Parse().WatchAllWaits);
        }
        finally
        {
            NativeMemory.Free(early);
            NativeMemory.Free(waiting);
            NativeMemory.Free(late);
        }
    }

    /// <summary>What a submission does to the writers: the list is marked submitted, then stamped with where it ends.</summary>
    private static void Submit(XboxObject* list, nint fence, ulong value)
    {
        ListMemoryWaits.Of(list)->SubmittedAt = Stopwatch.GetTimestamp();
        MemoryWaitWriters.Ran((nint)list, fence, value);
    }

    [Theory]
    [InlineData(false, true, true, (int)WaitOutcome.ReleasedUnmet)]
    [InlineData(true, true, false, (int)WaitOutcome.WriterSubmittedBefore)]
    [InlineData(true, false, true, (int)WaitOutcome.WriterSubmittedAfter)]
    [InlineData(true, false, false, (int)WaitOutcome.WriterSubmittedAfterByAnotherThread)]
    public void A_wait_with_a_known_writer_is_tabulated_by_when_and_by_whom_the_writer_was_submitted(bool met, bool writerBefore, bool sameThread, int outcome)
    {
        Assert.Equal((WaitOutcome)outcome, MemoryWaits.Outcome(met, writerBefore, sameThread));
    }

    [Fact]
    public void The_wait_keeps_its_flags_and_the_table_counts_each_kind()
    {
        var list = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);

        try
        {
            // The game's call: GREATER_EQUAL with flags 1, the engines that fetch indirect arguments and index data.
            delegate* unmanaged<XboxObject*, ulong, uint, ulong, uint, int> wait64 = &MemoryWaits.Wait64;
            Assert.Equal(0, wait64(list, Cell + 0x100, (uint)GreaterEqual, 7, 1));
            Assert.Equal(1u, ListMemoryWaits.Of(list)->Flags[0]);
        }
        finally
        {
            NativeMemory.Free(list);
        }

        const nint Pipeline = 0x7e57_3000;
        long before = MemoryWaitTable.Count(WaitOutcome.MetWithoutWriter);
        MemoryWaitTable.Ended(Pipeline, queue: 2, flags: 1, Cell, WaitOutcome.MetWithoutWriter, writerQueue: -1);
        MemoryWaitTable.Ended(Pipeline, queue: 2, flags: 1, Cell, WaitOutcome.MetWithoutWriter, writerQueue: -1);
        Assert.Equal(before + 2, MemoryWaitTable.Count(WaitOutcome.MetWithoutWriter));
        Assert.Contains("MetWithoutWriter", MemoryWaitTable.Summary);
    }

    [Fact]
    public void A_present_takes_the_first_allocator_whose_frame_is_done_and_none_while_all_are_queued()
    {
        // Allocators whose last frames end at fence values 7, 8 and 9; one never used (0).
        Assert.Equal(-1, PresentRecorder.Retired([7, 8, 9], 6));
        Assert.Equal(0, PresentRecorder.Retired([7, 8, 9], 7));
        Assert.Equal(1, PresentRecorder.Retired([10, 8, 9], 9));
        Assert.Equal(3, PresentRecorder.Retired([7, 8, 9, 0], 0));
        Assert.Equal(-1, PresentRecorder.Retired([], 100));
    }
}
