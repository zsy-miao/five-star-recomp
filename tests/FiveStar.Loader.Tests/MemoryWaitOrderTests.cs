// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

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
            MemoryWaitWriters.MarkSubmitted((nint)writer, queue: 2);
            MemoryWaitWriters.Wrote(next, Cell, 0x588, sizeof(ulong));

            Assert.True(MemoryWaitWriters.Submitted(Cell, GreaterEqual, 0x587, ulong.MaxValue, out var found));
            Assert.Equal(((nint)writer, 2, Environment.CurrentManagedThreadId), (found.List, found.Queue, found.Thread));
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

        // Recorded, the list submitted, recorded again: the first write is on its way, the second is not.
        history.Add(List, at: 10, value: 5, bytes: 8, recording: 1);
        history.Submitted(List, recording: 1, queue: 3, thread: 7);
        history.Add(List, at: 30, value: 6, bytes: 8, recording: 2);

        var entries = history.Entries();
        Assert.Equal(2, entries.Length);
        Assert.True(entries[0].Submitted);
        Assert.False(entries[1].Submitted);

        // Recorded again at 40 without a submission since 30: the write of 30 never ran.
        history.Add(List, at: 40, value: 7, bytes: 8, recording: 3);
        entries = history.Entries();
        Assert.Equal([5ul, 7ul], entries.Select(entry => entry.Value));

        // A second write of the same recording does not replace the first: both run with it.
        history.Add(List, at: 45, value: 8, bytes: 8, recording: 3);
        Assert.Equal([5ul, 7ul, 8ul], history.Entries().Select(entry => entry.Value));
        Assert.True(history.Last(out var last));
        Assert.Equal(8ul, last.Value);
    }

    [Fact]
    public void The_history_keeps_the_newest_writes_of_a_cell()
    {
        var history = new WriterHistory();
        Assert.False(history.Last(out _));

        for (int i = 0; i < WriterHistory.Capacity + 2; i++)
        {
            history.Add(0x1000 + i, at: i, value: (ulong)i, bytes: 8, recording: 1);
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
    public void A_wait_is_ordered_after_the_first_submitted_write_of_its_value_by_the_fence_of_that_writes_segment()
    {
        const ulong Own = Cell + 0x200;
        const nint Fence = 0x7e57_4000;
        const nint SegmentFence = 0x7e57_5000;
        var early = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);
        var cut = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);

        try
        {
            // One list writes frame 5. Another, cut at a wait, writes frame 6 before the wait and frame 7 after it.
            MemoryWaitWriters.Wrote(early, Own, 5, sizeof(ulong));
            MemoryWaitWriters.Wrote(cut, Own, 6, sizeof(ulong));
            ListSegments.Of(cut)->Count = 1;
            MemoryWaitWriters.Wrote(cut, Own, 7, sizeof(ulong));

            // Nothing is submitted: no submission to wait for.
            Assert.False(MemoryWaitWriters.Ran(Own, GreaterEqual, 5, ulong.MaxValue, out _));

            // The whole list ran as submission 10; of the cut list only the first segment is on the queue so far.
            Submit(early, Fence, 10);
            MemoryWaitWriters.MarkSubmitted((nint)cut, queue: 1);
            MemoryWaitWriters.Ran((nint)cut, 0, new WriterEntry { Fence = SegmentFence, FenceValue = 4, QueueFence = Fence, QueueValue = 11 });

            Assert.True(MemoryWaitWriters.Ran(Own, GreaterEqual, 5, ulong.MaxValue, out var run));
            Assert.Equal((Fence, 10ul, (nint)early), (run.Fence, run.FenceValue, run.List));

            // Frame 6's reader waits for the segment's own fence, not for the list's later wait; the queue is still named.
            Assert.True(MemoryWaitWriters.Ran(Own, GreaterEqual, 6, ulong.MaxValue, out run));
            Assert.Equal((SegmentFence, 4ul, Fence, 11ul), (run.Fence, run.FenceValue, run.QueueFence, run.QueueValue));
            Assert.False(MemoryWaitWriters.Ran(Own, GreaterEqual, 7, ulong.MaxValue, out _));

            // The second segment runs; the end of the submission stamps nothing twice.
            MemoryWaitWriters.Ran((nint)cut, 1, new WriterEntry { Fence = SegmentFence, FenceValue = 5, QueueFence = Fence, QueueValue = 11 });
            Submit(cut, Fence, 11);
            Assert.True(MemoryWaitWriters.Ran(Own, GreaterEqual, 7, ulong.MaxValue, out run));
            Assert.Equal((SegmentFence, 5ul), (run.Fence, run.FenceValue));

            // A write recorded after the submission is not on the queue: no stamp reaches it.
            MemoryWaitWriters.Wrote(early, Own, 9, sizeof(ulong));
            Assert.False(MemoryWaitWriters.Ran(Own, GreaterEqual, 9, ulong.MaxValue, out _));
            Assert.False(new FiveStar.Loader.Host.CommandLineParser([]).Parse().WatchAllWaits);
            Assert.True(new FiveStar.Loader.Host.CommandLineParser(["--watch-all-waits"]).Parse().WatchAllWaits);
        }
        finally
        {
            NativeMemory.Free(early);
            NativeMemory.Free(cut);
        }
    }

    [Fact]
    public void A_list_cut_at_its_waits_whose_segments_were_not_stamped_is_not_ordered_by_the_end_of_its_submission()
    {
        const ulong Own = Cell + 0x400;
        var cut = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);

        try
        {
            // The list writes, then waits (one segment closed). On a queue's first submission no segment fence exists.
            MemoryWaitWriters.Wrote(cut, Own, 3, sizeof(ulong));
            ListSegments.Of(cut)->Count = 1;
            Submit(cut, 0x7e57_6000, 1);

            // Its write is on its way, but the end of the submission is behind the list's own wait: no fence to wait for.
            Assert.True(MemoryWaitWriters.Submitted(Own, GreaterEqual, 3, ulong.MaxValue, out _));
            Assert.False(MemoryWaitWriters.Ran(Own, GreaterEqual, 3, ulong.MaxValue, out _));
        }
        finally
        {
            NativeMemory.Free(cut);
        }
    }

    /// <summary>What a submission does to the writers: the list is marked submitted, then stamped with where it ends.</summary>
    private static void Submit(XboxObject* list, nint fence, ulong value)
    {
        MemoryWaitWriters.MarkSubmitted((nint)list, queue: 1);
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
    public void A_cross_queue_message_of_the_debug_layer_is_counted_with_the_waits_of_the_list_that_caused_it()
    {
        const string Message = "ID3D12CommandQueue1::ExecuteCommandLists: Simultaneous-access or Buffer Resource (0x000002007E570010:'Unnamed Object') is still referenced by write GPU operations in-flight on another Command Queue (0x000002007E570020:'Unnamed ID3D12CommandQueue Object'). It is not safe to start write GPU operations now on this Command Queue (0x000002007E570030:'Unnamed ID3D12CommandQueue Object').";

        // A list without waits, then one that waits on a cell with no writer submitted: neither is ordered after that queue.
        FiveStar.Loader.Shims.D3D12X.DebugLayer.QueueHazards.List(3, 0);
        FiveStar.Loader.Shims.D3D12X.DebugLayer.QueueHazards.Message(Message);
        FiveStar.Loader.Shims.D3D12X.DebugLayer.QueueHazards.List(4, 0);
        FiveStar.Loader.Shims.D3D12X.DebugLayer.QueueHazards.Waited(-1);
        FiveStar.Loader.Shims.D3D12X.DebugLayer.QueueHazards.Message(Message);
        FiveStar.Loader.Shims.D3D12X.DebugLayer.QueueHazards.Message("another message");

        string[] lines = FiveStar.Loader.Shims.D3D12X.DebugLayer.QueueHazards.Lines();
        Assert.Contains(lines, line => line.Contains("buffer 0x2007e570010") && line.Contains("started on queue #3") && line.EndsWith(": None", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("started on queue #4") && line.EndsWith(": OnOtherCells", StringComparison.Ordinal));
    }

    [Fact]
    public void A_list_of_cache_flushes_only_is_left_out_when_submitted_again_while_queued()
    {
        var list = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);

        try
        {
            // Nothing recorded is not a list of flushes; two flushes and nothing else is.
            Assert.False(ListSubmissions.OnlyOrders((nint)list));
            ListSegments.Of(list)->Commands = 2;
            ListMemoryWaits.Of(list)->Flushes = 2;
            Assert.True(ListSubmissions.OnlyOrders((nint)list));

            // The mark is taken once: the submission after it runs again.
            ListSubmission.Of((nint)list)->LeftOut = 1;
            Assert.True(ListSubmissions.LeftOut((nint)list));
            Assert.False(ListSubmissions.LeftOut((nint)list));

            // Any other command, a write or a wait makes it a list that has to run.
            ListSegments.Of(list)->Commands = 3;
            Assert.False(ListSubmissions.OnlyOrders((nint)list));
            ListSegments.Of(list)->Commands = 2;
            ListMemoryWaits.Of(list)->Wrote(Cell + 0x300);
            Assert.False(ListSubmissions.OnlyOrders((nint)list));
        }
        finally
        {
            NativeMemory.Free(list);
        }
    }

    [Fact]
    public void A_gpu_tick_lands_on_the_consoles_clock_through_the_queues_calibration()
    {
        const ulong GpuFrequency = 25_000_000;
        const long CpuFrequency = 10_000_000;

        // Calibration: GPU tick 1,000,000 at CPU counter 30,000,000 (3 s). A tick 0.5 s later is 3.5 s at 100 MHz.
        Assert.Equal(350_000_000ul, GpuTimestamps.ToConsole(1_000_000 + 12_500_000, GpuFrequency, 1_000_000, 30_000_000, CpuFrequency));

        // A tick before the calibration, and two ticks of one list 1 ms apart, keep their distance.
        Assert.Equal(290_000_000ul, GpuTimestamps.ToConsole(500_000, GpuFrequency, 3_000_000, 30_000_000, CpuFrequency));
        ulong first = GpuTimestamps.ToConsole(5_000_000, GpuFrequency, 1_000_000, 30_000_000, CpuFrequency);
        ulong second = GpuTimestamps.ToConsole(5_025_000, GpuFrequency, 1_000_000, 30_000_000, CpuFrequency);
        Assert.Equal(100_000ul, second - first);

        // No frequency (a queue without timestamps): the tick as it is.
        Assert.Equal(42ul, GpuTimestamps.ToConsole(42, 0, 0, 0, CpuFrequency));
        Assert.True(new FiveStar.Loader.Host.CommandLineParser(["--cpu-timestamps"]).Parse().CpuTimestamps);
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
