// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Command-list slots 73 and 74 (X-only), Wait32BitValueX and Wait64BitValueX: the queue does not go on until a value in
/// memory compares true (<see cref="MemoryComparison"/>).
/// <list type="bullet">
/// <item>73 (address, comparison, dword, mask, flags) (*inferred* from XCL's notes; no call site identified).</item>
/// <item>74 (address, comparison, qword, flags): the game passes GREATER_EQUAL and flags 1 (0x142484b0c); the whole
/// 64 bits are compared. Its callers: a frame number at a record's +0x50 (0x144e39e60) and the progress counter
/// 0x146891a00 at the cell 0x1475e75d0 (0x14031a6f0), which the CPU itself writes there at 0x14044b6c3.</item>
/// </list>
/// The desktop has no memory wait. A wait recorded after work splits the list there (<see cref="ListSplits"/>), so
/// each wait precedes a desktop list of its own (<see cref="ListMemoryWaits"/>). At submission a segment whose waits do
/// not all hold yet is preceded by a desktop queue Wait on that queue's fence of this class, and a watcher thread
/// signals it once memory holds. Each queue's waits are released in its submission order, independently of the other
/// queues: the writer of a cell is a bottom-of-pipe write on another queue (0x1406c6630, 0x1407d2150: the frame number
/// into a record's +0x50 cell), and one fence for all queues held that writer behind an unrelated wait.
/// <para>
/// A wait is never released unmet, as on the console, where a wait has no timeout and nothing but its write ends it.
/// What the console does not have is a CPU thread blocked on GPU work: there ExecuteCommandLists, PresentX and Map
/// return at once. Where the shim blocks one (a list submitted again while its last run is queued, a capture that
/// waits for the presenting queue), the work it waits for may stand behind a wait whose writer that thread, or one
/// that waits for it, submits next: a cycle of ours. So the shim's own blocks give way instead: the present recorder
/// takes another allocator, the present throttle and the swap chain's latency wait stop waiting
/// (<see cref="Starves"/>), and the blocks that cannot give way release the waits that starve them, logged as an
/// error with the lists (<see cref="CpuBlocked"/>). A wait still unmet after <see cref="TimeoutMilliseconds"/> is
/// released and logged as an error each time. <c>--release-waits</c> (<see cref="Heuristic"/>) brings back the
/// releases by time that this replaced.
/// </para>
/// </summary>
internal static unsafe class MemoryWaits
{
    public const int Wait32Slot = 73;
    public const int Wait64Slot = 74;

    /// <summary>A wait that has not held by then is released, an error: a missing write must not hold a queue for ever.</summary>
    public const long TimeoutMilliseconds = 5000;

    /// <summary>The default of <see cref="PresentIdleMilliseconds"/>.</summary>
    public const long DefaultPresentIdleMilliseconds = 250;

    /// <summary>
    /// A wait held past a present goes once no list was submitted for this long (the CPU may be blocked on it;
    /// <c>--present-wait-idle</c>).
    /// </summary>
    public static long PresentIdleMilliseconds { get; set; } = DefaultPresentIdleMilliseconds;

    /// <summary>A wait held past a present goes after this long however busy the submitting threads are.</summary>
    public const long PresentHoldMilliseconds = 250;

    /// <summary>ID3D12CommandQueue::Wait; ID3D12Fence::Signal; ID3D12Device::CreateFence (d3d12.h).</summary>
    private const int QueueWaitSlot = 15;
    private const int QueueSignalSlot = 14;
    private const int FenceSignalSlot = 10;
    private const int GetCompletedValueSlot = 8;
    private const int CreateFenceSlot = 36;

    private const int DwordBytes = 4;
    private const int QwordBytes = 8;
    private const long DetailedEvents = 16;
    private const int PollMilliseconds = 1;
    private const int PassMilliseconds = 50;
    private const int IdleMilliseconds = 100;
    private const long StallMilliseconds = 1500;
    private const int StallDumps = 3;
    private const int StallFrames = 24;
    private const int MaxChain = 8;
    private const int NoQueue = -1;
    private const int MaxEdges = 64;
    private const long ReportedInFull = 64;

    private static readonly Guid FenceIid = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
    private static readonly object Gate = new();
    private static readonly Dictionary<nint, QueueWaits> Queues = [];
    private static readonly AutoResetEvent Wake = new(false);
    private static readonly List<nint> Followed = [];
    private static readonly Dictionary<nint, List<QueueEdge>> Edges = [];
    private static readonly Dictionary<nint, SegmentSignals> SegmentFences = [];

    /// <summary>A copy of <see cref="Followed"/> read without <see cref="Gate"/> (<see cref="QueueNumber"/>).</summary>
    private static nint[] _followedQueues = [];

    private static Thread? _watcher;
    private static LoaderLog? _log;
    private static long _recorded;
    private static long _held;
    private static long _deferred;
    private static long _timedOut;
    private static long _dropped;
    private static long _notKept;
    private static long _ownWriteUnmet;
    private static long _writerReports;
    private static long _releasedForCpu;
    private static long _lastActivity;
    private static int _lastSubmitter;
    private static long _byFence;
    private static long _watchedTickets;
    private static long _watchedMilliseconds;
    private static long _ownWriteUnknown;
    private static long _unmetReports;
    private static int _throttling;
    private static ulong _lastStallTicket;
    private static ulong _stallToDump;
    private static int _stallDumps;
    private static Diagnostics.ThreadStacks? _stacks;

    /// <summary>
    /// <c>--keep-waits-at-present</c>: a present does not release the pending waits (<see cref="ReleaseAll"/>); the
    /// present throttle's release after 250 ms and the release before a CPU block still break a cycle.
    /// </summary>
    public static bool KeepAtPresent { get; set; }

    /// <summary>
    /// <c>--keep-all-waits</c> (a test): no release path lets a wait go unmet (present, present hold, throttle, CPU block,
    /// present recorder); only the timeout ends a cycle, and the sample line's released-unmet counts stay 0 otherwise.
    /// </summary>
    public static bool KeepAll
    {
        get => Keep.All(kept => kept);
        set => Array.Fill(Keep, value);
    }

    /// <summary><c>--keep-waits &lt;reason,...&gt;</c> (a test): the release paths, by <see cref="WaitRelease"/>, that keep their waits.</summary>
    public static bool[] Keep { get; } = new bool[Enum.GetValues<WaitRelease>().Length];

    /// <summary>
    /// <c>--release-waits</c>: the releases by time and place this class had before the shim's own blocks gave way
    /// (at a present after a hold, by the throttle, before a CPU block, for the present recorder), each unless
    /// <see cref="Keep"/> says otherwise. Off, none of them releases a wait.
    /// </summary>
    public static bool Heuristic { get; set; }

    private static bool Keeps(WaitRelease reason) => !Heuristic || Keep[(int)reason];

    /// <summary>
    /// A wait whose writer is already submitted waits for that submission's fence on the GPU (<see cref="AfterWriter"/>);
    /// off (<c>--watch-all-waits</c>), every unmet wait is watched in memory.
    /// </summary>
    public static bool ByFence { get; set; } = true;

    /// <summary>Waits ordered on the GPU after their writer's submission, with no watcher.</summary>
    public static long OrderedByFence => Interlocked.Read(ref _byFence);

    /// <summary>Tickets the watcher signalled, and the milliseconds from their submission to the Signal summed (what a queue can stand behind them at most).</summary>
    public static (long Tickets, long Milliseconds) Watched => (Interlocked.Read(ref _watchedTickets), Interlocked.Read(ref _watchedMilliseconds));

    /// <summary>Waits recorded, met at submission, waited for on the GPU, released by the timeout, released for a CPU wait, and not kept.</summary>
    public static (long Recorded, long Held, long Deferred, long TimedOut, long ReleasedForCpu, long Dropped) Counts =>
        (Interlocked.Read(ref _recorded), Interlocked.Read(ref _held), Interlocked.Read(ref _deferred), Interlocked.Read(ref _timedOut), Interlocked.Read(ref _releasedForCpu), Interlocked.Read(ref _dropped));

    /// <summary>Binds the slots for a new device: its waits start over on a fence of that device.</summary>
    public static void Bind(XboxObjects objects, LoaderLog log)
    {
        lock (Gate)
        {
            _log = log;

            // A queue of the old device still waiting goes on: no ticket is left without its Signal.
            foreach (var state in Queues.Values)
            {
                SignalAll(state);
            }

            Queues.Clear();
            Followed.Clear();
            Volatile.Write(ref _followedQueues, []);
            Edges.Clear();
            SegmentFences.Clear();
        }

        delegate* unmanaged<XboxObject*, ulong, uint, uint, uint, uint, int> wait32 = &Wait32;
        delegate* unmanaged<XboxObject*, ulong, uint, ulong, uint, int> wait64 = &Wait64;
        objects.SetHandler(XboxInterfaceKind.CommandList, Wait32Slot, (nint)wait32);
        objects.SetHandler(XboxInterfaceKind.CommandList, Wait64Slot, (nint)wait64);
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static int Wait32(XboxObject* self, ulong address, uint comparison, uint value, uint mask, uint flags)
    {
        try
        {
            IndirectGather.WaitRecorded(self);
            Record(self, address, DwordBytes, (int)comparison, value, mask, flags);

            return HResult.Ok;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "MemoryWaits.Wait32");

            return HResult.Fail;
        }
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static int Wait64(XboxObject* self, ulong address, uint comparison, ulong value, uint flags)
    {
        try
        {
            IndirectGather.WaitRecorded(self);
            RetireWaits.Recorded(self, address, value);
            Record(self, address, QwordBytes, (int)comparison, value, ulong.MaxValue, flags);

            return HResult.Ok;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "MemoryWaits.Wait64");

            return HResult.Fail;
        }
    }

    [HotPath]
    private static void Record(XboxObject* list, ulong address, int bytes, int comparison, ulong value, ulong mask, uint flags)
    {
        Interlocked.Increment(ref _recorded);
        Memory.MemoryCensus.Gpu(address, (ulong)bytes, write: false);
        var waits = ListMemoryWaits.Of(list);

        if (!MemoryComparison.Blocks(comparison) || MetByOwnWrite(list, address, bytes, comparison, value, mask))
        {
            Interlocked.Increment(ref _dropped);

            return;
        }

        if (waits->HasWritten(address))
        {
            KeptAfterOwnWrite(address, comparison, value);
        }

        var activity = ListActivity.Of(list);
        int work = activity->Draws + activity->Dispatches + activity->Indirect + waits->Writes + ListSegments.Of(list)->Commands;

        // Any command recorded since the last split runs before the wait: it goes into a segment of its own. A wait right
        // after another, or at the list's start, joins the waits before the current segment.
        if (work != waits->WorkAtSplit)
        {
            if (!ListSplits.Split(list))
            {
                Interlocked.Increment(ref _dropped);
                IndirectGather.Close(list);
                NotKept(list, address, value, work, flags);

                return;
            }

            waits->WorkAtSplit = work;
        }

        if (!waits->Record(address, bytes, comparison, value, mask, ListSegments.Of(list)->Count, flags))
        {
            Interlocked.Increment(ref _dropped);
            IndirectGather.Close(list);
            NotKept(list, address, value, work, flags);
        }
    }

    /// <summary>
    /// Whether a wait after the list's own write to <paramref name="address"/> in this recording is met by the list's
    /// order: the value it wrote last meets the wait. A value that does not is one another queue has to write, and the
    /// wait is kept. It is kept too when what the list wrote is not known (the write was narrower than the wait, or
    /// fell out of the cell's history): no wait is dropped unseen, and the watcher reads the cell (counted,
    /// <see cref="OwnWritesUnknown"/>).
    /// </summary>
    internal static bool MetByOwnWrite(XboxObject* list, ulong address, int bytes, int comparison, ulong value, ulong mask)
    {
        if (!ListMemoryWaits.Of(list)->HasWritten(address))
        {
            return false;
        }

        if (!MemoryWaitWriters.OwnWrite((nint)list, address, out ulong written, out int writtenBytes) || writtenBytes < bytes)
        {
            Interlocked.Increment(ref _ownWriteUnknown);

            return false;
        }

        return MemoryComparison.Holds(comparison, written, value, mask);
    }

    /// <summary>Waits kept after their list's own write to the cell because what it wrote there was not known.</summary>
    public static long OwnWritesUnknown => Interlocked.Read(ref _ownWriteUnknown);

    private static void KeptAfterOwnWrite(ulong address, int comparison, ulong value)
    {
        if (Interlocked.Increment(ref _ownWriteUnmet) <= DetailedEvents)
        {
            _log?.Info($"  [memory wait] kept after the list's own write to 0x{address:x}: the wait (op {comparison}) is for 0x{value:x}");
        }
    }

    private static void NotKept(XboxObject* list, ulong address, ulong value, int work, uint flags)
    {
        long count = Interlocked.Increment(ref _notKept);
        MemoryWaitReleases.NotKept();
        MemoryWaitTable.Ended(ListActivity.Of(list)->Pipeline, NoQueue, flags, address, WaitOutcome.NotWaitedFor, NoQueue);

        if (count <= DetailedEvents)
        {
            _log?.Info($"  [memory wait] not kept: 0x{address:x} to reach 0x{value:x}, after {work} commands of its list (no split possible or no room)");
        }
    }

    /// <summary>Whether <paramref name="list"/> (a wrapper) recorded waits or was split.</summary>
    [HotPath]
    public static bool HasWaits(nint list)
    {
        return ListMemoryWaits.Of((XboxObject*)list)->Count != 0 || ListSegments.Of((XboxObject*)list)->Count != 0;
    }

    /// <summary>
    /// Before <paramref name="queue"/> runs segment <paramref name="segment"/> of <paramref name="list"/> (a wrapper):
    /// returns at once; when a wait before that segment does not hold yet, the queue first waits on the GPU until the
    /// watcher releases it.
    /// </summary>
    [HotPath]
    public static void Before(XboxQueueObject* queue, nint list, int segment)
    {
        var waits = ListMemoryWaits.Of((XboxObject*)list);
        int open = 0;
        var pending = stackalloc PendingWait[ListMemoryWaits.Capacity];

        for (int i = 0; i < waits->Count; i++)
        {
            if (waits->Segment[i] != segment)
            {
                continue;
            }

            var wait = new PendingWait(waits->Address[i], waits->Bytes[i], waits->Comparison[i], waits->Value[i], waits->Mask[i]) { Pipeline = ListActivity.Of((XboxObject*)list)->Pipeline, List = list, Flags = waits->Flags[i] };

            if (DebugLayer.QueueHazards.Enabled)
            {
                NoteForHazards(wait);
            }

            if (!wait.Resolve())
            {
                Interlocked.Increment(ref _dropped);
                MemoryWaitReleases.Unreadable();
                MemoryWaitTable.Ended(wait.Pipeline, queue->Number, wait.Flags, wait.Address, WaitOutcome.NotWaitedFor, NoQueue);
            }
            else if (wait.Met())
            {
                Interlocked.Increment(ref _held);
                MemoryWaitTable.Ended(wait.Pipeline, queue->Number, wait.Flags, wait.Address, WaitOutcome.MetAtSubmission, NoQueue);
            }
            else if (!AfterWriter(queue, wait))
            {
                wait.WriterBefore = MemoryWaitWriters.Submitted(wait.Address, wait.Comparison, wait.Value, wait.Mask, out _);
                wait.Thread = Environment.CurrentManagedThreadId;
                pending[open++] = wait;
            }
        }

        if (open != 0)
        {
            Defer(queue, pending, open);
        }
    }

    /// <summary>
    /// A wait whose write is already on a queue is ordered on the GPU, by identity: the waiting queue waits for the
    /// writer's submission on that queue's shim fence (nothing when the writer is earlier on the same queue), with no
    /// watcher and no look at memory. That is at least as late as the console, which goes on at the write itself.
    /// False when no such write is submitted (or <see cref="ByFence"/> is off): the wait is watched in memory.
    /// </summary>
    private static bool AfterWriter(XboxQueueObject* queue, in PendingWait wait)
    {
        if (!ByFence || queue->Fence == 0 || !MemoryWaitWriters.Ran(wait.Address, wait.Comparison, wait.Value, wait.Mask, out var run))
        {
            return false;
        }

        int writerQueue = run.Queue;

        if (run.QueueFence != queue->Fence)
        {
            QueueWaitsFor(queue, run.QueueFence, run.QueueValue);
            nint inner = queue->Header.Inner;
            _ = ((delegate* unmanaged<nint, nint, ulong, int>)ComObject.Slot(inner, QueueWaitSlot))(inner, run.Fence, run.FenceValue);
            DebugLayer.FrameTimeline.QueueEvent(queue->Number, "wait: after the writer's segment", writerQueue);
        }

        Interlocked.Increment(ref _byFence);
        MemoryWaitTable.Ended(wait.Pipeline, queue->Number, wait.Flags, wait.Address, WaitOutcome.OrderedAfterWriter, writerQueue);

        return true;
    }

    /// <summary>
    /// Segment <paramref name="segment"/> of <paramref name="list"/> (a wrapper), a list cut at its waits, was just
    /// given to <paramref name="queue"/>: when the list writes cells, the queue signals its fence of segments, and the
    /// segment's writes are stamped with it. A reader ordered after one of them (<see cref="AfterWriter"/>) then waits
    /// for that segment only, not for the list's later waits.
    /// </summary>
    public static void SegmentRan(XboxQueueObject* queue, nint list, int segment)
    {
        if (!ByFence || queue->Fence == 0 || ListMemoryWaits.Of((XboxObject*)list)->Writes == 0)
        {
            return;
        }

        var run = new WriterEntry { QueueFence = queue->Fence, QueueValue = Volatile.Read(ref queue->Signaled) + 1 };

        lock (Gate)
        {
            if (!SegmentFence((nint)queue, out run.Fence, out run.FenceValue))
            {
                return;
            }
        }

        nint inner = queue->Header.Inner;
        _ = ((delegate* unmanaged<nint, nint, ulong, int>)ComObject.Slot(inner, QueueSignalSlot))(inner, run.Fence, run.FenceValue);
        MemoryWaitWriters.Ran(list, segment, run);
    }

    /// <summary>The queue's fence of segments, made at its first use, and its next value; false when none could be made.</summary>
    private static bool SegmentFence(nint queue, out nint fence, out ulong value)
    {
        value = 0;

        if (!SegmentFences.TryGetValue(queue, out var segments))
        {
            segments = new SegmentSignals(CreateFence());
            SegmentFences.Add(queue, segments);
        }

        fence = segments.Fence;

        if (fence == 0)
        {
            return false;
        }

        value = ++segments.Signaled;

        return true;
    }

    private static void Defer(XboxQueueObject* queue, PendingWait* waits, int count)
    {
        lock (Gate)
        {
            if (!Queues.TryGetValue((nint)queue, out var state))
            {
                nint fence = CreateFence();

                if (fence == 0)
                {
                    return;
                }

                state = new QueueWaits(fence, (nint)queue);
                Queues.Add((nint)queue, state);
            }

            ulong ticket = ++state.Tickets;
            long deadline = Environment.TickCount64 + TimeoutMilliseconds;
            ulong mark = Volatile.Read(ref queue->Signaled);

            for (int i = 0; i < count; i++)
            {
                state.Pending.Enqueue(waits[i] with { Ticket = ticket, Deadline = deadline, Mark = mark });
            }

            nint inner = queue->Header.Inner;
            _ = ((delegate* unmanaged<nint, nint, ulong, int>)ComObject.Slot(inner, QueueWaitSlot))(inner, state.Fence, ticket);
            DebugLayer.FrameTimeline.WaitEnqueued(queue->Number, ticket);
        }

        long deferred = Interlocked.Add(ref _deferred, count);

        if (deferred <= DetailedEvents)
        {
            var first = waits[0];
            _log?.Info($"  [memory wait] queue #{queue->Number} (thread {Environment.CurrentManagedThreadId}) waits for 0x{first.Address:x} (op {first.Comparison}) to reach 0x{first.Value:x}; it holds 0x{first.Current():x}; writer: {MemoryWaitWriters.Describe(first.Address)}");
        }

        Wake.Set();
    }

    /// <summary>
    /// Before the CPU blocks on the queue whose shim fence is <paramref name="fence"/> (<see cref="ListSubmissions"/>):
    /// that queue's pending waits are released at once. The console never blocks there, and the writer such a wait
    /// needs may come from the blocked thread (a cycle the console does not have); returns how many were released.
    /// </summary>
    public static int ReleaseBehind(nint fence)
    {
        int released = 0;

        if (Keeps(WaitRelease.CpuBlock))
        {
            return released;
        }

        lock (Gate)
        {
            foreach (var (queue, state) in Queues)
            {
                if (((XboxQueueObject*)queue)->Fence != fence || state.Pending.Count == 0)
                {
                    continue;
                }

                released = state.Pending.Count;
                state.ReleaseNow = true;
                state.Reason = WaitRelease.CpuBlock;
            }
        }

        if (released != 0)
        {
            Interlocked.Add(ref _releasedForCpu, released);
            Wake.Set();
        }

        return released;
    }

    /// <summary>
    /// When the present throttle has waited a while (<see cref="Present.GpuFrameThrottle"/>) or the present blocks on
    /// the GPU: every queue's pending waits are released, as the writers they need may come from the blocked thread.
    /// At a present (<see cref="WaitRelease.Present"/>) they are held on instead (<see cref="HoldPastPresent"/>).
    /// Returns how many were released or held; <paramref name="reason"/> is counted for those not met by then.
    /// </summary>
    public static int ReleaseAll(WaitRelease reason)
    {
        int released = 0;

        if (Keeps(reason))
        {
            return released;
        }

        lock (Gate)
        {
            foreach (var state in Queues.Values)
            {
                released += state.Pending.Count;

                if (state.Pending.Count == 0)
                {
                    continue;
                }

                if (reason == WaitRelease.Present)
                {
                    HoldPastPresent(state);

                    continue;
                }

                state.ReleaseNow = true;
                state.Reason = reason;
            }
        }

        if (reason == WaitRelease.Present)
        {
            Wake.Set();

            return released;
        }

        if (released != 0)
        {
            Interlocked.Add(ref _releasedForCpu, released);
            Wake.Set();
        }

        return released;
    }

    /// <summary>
    /// The present recorder is about to block until desktop queue <paramref name="inner"/> runs its last copy, which is
    /// queued behind that queue's held waits: those are released (the writers may come from the presenting thread);
    /// other queues' waits stay. Returns how many were pending.
    /// </summary>
    public static int ReleaseOn(nint inner)
    {
        int released = 0;

        if (Keeps(WaitRelease.PresentBlock))
        {
            return released;
        }

        lock (Gate)
        {
            foreach (var (queue, state) in Queues)
            {
                if (((XboxQueueObject*)queue)->Header.Inner != inner || state.Pending.Count == 0)
                {
                    continue;
                }

                released += state.Pending.Count;
                state.ReleaseNow = true;
                state.Reason = WaitRelease.PresentBlock;
            }
        }

        if (released != 0)
        {
            Interlocked.Add(ref _releasedForCpu, released);
            Wake.Set();
        }

        return released;
    }

    /// <summary>
    /// At a present the queue's pending waits are held on, not released: the writer is usually next frame's work that
    /// the presenting thread submits right after, and a wait whose writer is then submitted holds until the write lands
    /// (<see cref="WriterInFlight"/>). Releasing them at once let about 5% of the held waits go unmet (w502: VisHair,
    /// meshlet_culling's PackInstances, InterpolateStrandStyle). They still go when the CPU stops submitting
    /// (<see cref="PresentReleases"/>), since it may then be blocked on a held queue, which the console never is.
    /// </summary>
    private static void HoldPastPresent(QueueWaits state)
    {
        // The hold of waits already held runs on from their first present.
        if (state.Pending.Peek().Ticket > state.PresentTicket)
        {
            state.PresentAt = Environment.TickCount64;
        }

        state.PresentTicket = state.Tickets;
    }

    /// <summary>
    /// Whether waits held past a present go now: after <see cref="PresentHoldMilliseconds"/>, or once no list was
    /// submitted for <see cref="PresentIdleMilliseconds"/> outside the present throttle (which releases what it waits
    /// behind itself, <see cref="ReleaseAhead"/>).
    /// </summary>
    internal static bool PresentReleases(long heldMilliseconds, long idleMilliseconds, bool throttling)
    {
        return heldMilliseconds >= PresentHoldMilliseconds || (!throttling && idleMilliseconds >= PresentIdleMilliseconds);
    }

    /// <summary>Whether work up to <paramref name="due"/> on a queue runs after a wait deferred when the queue was submitted to <paramref name="mark"/>.</summary>
    internal static bool Behind(ulong mark, ulong due)
    {
        return due > mark;
    }

    /// <summary>A list was submitted, or the present throttle stopped waiting: the CPU is not blocked.</summary>
    [HotPath]
    public static void Activity()
    {
        Volatile.Write(ref _lastActivity, Stopwatch.GetTimestamp());
    }

    /// <summary>The present throttle starts (<paramref name="on"/>) or stops waiting for the GPU.</summary>
    public static void Throttling(bool on)
    {
        if (on)
        {
            Interlocked.Increment(ref _throttling);

            return;
        }

        Interlocked.Decrement(ref _throttling);
        Activity();
    }

    /// <summary>
    /// The present throttle is about to wait until <paramref name="queue"/> (a wrapper) runs its submissions up to
    /// <paramref name="due"/>: when that work is behind a pending wait, the queue's waits are released (those whose
    /// writer is in flight stay), as the writer may be work the throttled thread submits next.
    /// </summary>
    public static void ReleaseAhead(nint queue, ulong due)
    {
        if (Keeps(WaitRelease.Throttle))
        {
            return;
        }

        lock (Gate)
        {
            if (Queues.TryGetValue(queue, out var state) && state.Pending.TryPeek(out var front) && Behind(front.Mark, due))
            {
                state.ReleaseNow = true;
                state.Reason = WaitRelease.Throttle;
            }
        }

        Wake.Set();
    }

    private static long SinceActivity()
    {
        return (long)Stopwatch.GetElapsedTime(Volatile.Read(ref _lastActivity)).TotalMilliseconds;
    }

    /// <summary>Reports a submitted list whose recorded writes a queue is waiting for (the first <see cref="DetailedEvents"/>).</summary>
    public static void WriterSubmitted(nint list, int queue)
    {
        if (Interlocked.Read(ref _writerReports) >= DetailedEvents || Interlocked.Read(ref _deferred) == 0)
        {
            return;
        }

        var waits = ListMemoryWaits.Of((XboxObject*)list);
        int written = Math.Min(waits->Writes, ListMemoryWaits.WriteCapacity);

        lock (Gate)
        {
            foreach (var state in Queues.Values)
            {
                foreach (var pending in state.Pending)
                {
                    for (int i = 0; i < written; i++)
                    {
                        if (waits->Written[i] == pending.Address && Interlocked.Increment(ref _writerReports) <= DetailedEvents)
                        {
                            long late = Environment.TickCount64 - pending.Deadline + TimeoutMilliseconds;
                            _log?.Info($"  [memory wait] the writer of 0x{pending.Address:x}, list 0x{list:x}, submitted to queue #{queue} {late} ms after the wait (thread {Environment.CurrentManagedThreadId})");
                        }
                    }
                }
            }
        }
    }

    /// <summary>A fence of the desktop device for one queue's waits, and the watcher once; 0 when none could be made.</summary>
    private static nint CreateFence()
    {
        nint device = ShimContext.Runtime.D3D12X.Objects.DesktopDevice;

        if (device == 0)
        {
            return 0;
        }

        Guid iid = FenceIid;
        nint fence = 0;
        int hr = ((delegate* unmanaged<nint, ulong, int, Guid*, nint*, int>)ComObject.Slot(device, CreateFenceSlot))(device, 0, 0, &iid, &fence);

        if (HResult.Failed(hr))
        {
            _log?.Warn($"[memory wait] no fence: {HResult.Format(hr)}; waits are not kept");

            return 0;
        }

        if (_watcher is null)
        {
            _watcher = new Thread(Watch) { IsBackground = true, Name = "fivestar memory waits" };
            _watcher.Start();
        }

        return fence;
    }

    /// <summary>
    /// The watcher: per queue, releases the oldest waits that hold or timed out, signalling each ticket once its group is
    /// done. Every millisecond it reads the queues' front waits without the waits' lock (a submission never waits on the
    /// scan); the locked pass that releases runs when one of them holds, a release was asked for, a present hold is on,
    /// or every <see cref="PassMilliseconds"/> for the deadlines and the stall reports. A submission or a release wakes it
    /// at once. It spun before (up to 2,000 Thread.Yield calls under the lock between reads): a quarter of a core at the
    /// prompt, met by every submission on the lock.
    /// </summary>
    private static void Watch()
    {
        var fronts = new List<PendingWait>();
        long lastPass = 0;

        while (true)
        {
            bool flagged = Fronts(fronts);

            if (fronts.Count == 0)
            {
                Wake.WaitOne(IdleMilliseconds);

                continue;
            }

            bool released = false;
            long now = Environment.TickCount64;

            if (flagged || now - lastPass >= PassMilliseconds || fronts.Exists(static front => front.Met()))
            {
                lastPass = now;
                released = Pass();
            }

            if (_stallToDump != 0)
            {
                DumpStall();
            }

            if (!released)
            {
                Wake.WaitOne(PollMilliseconds);
            }
        }
    }

    /// <summary>Each queue's front wait, copied under the lock; true when a release or a present hold asks for a pass.</summary>
    private static bool Fronts(List<PendingWait> fronts)
    {
        fronts.Clear();
        bool flagged = false;

        lock (Gate)
        {
            foreach (var state in Queues.Values)
            {
                if (state.Pending.TryPeek(out var front))
                {
                    fronts.Add(front);
                    flagged |= state.ReleaseNow || state.PresentTicket != 0;
                }
            }
        }

        return flagged;
    }

    /// <summary>The locked pass: every queue's waits that hold or have to go are released; true when one was.</summary>
    private static bool Pass()
    {
        bool waiting = false;
        bool released = false;

        try
        {
            lock (Gate)
            {
                foreach (var state in Queues.Values)
                {
                    released |= Release(state, ref waiting);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The watcher is the only Signal of the queues' waits: it never ends, and what it held goes on.
            ReleaseAfter(exception);
        }

        return released;
    }

    /// <summary>After a failed watch every queue's pending waits are released, so no queue waits on a ticket nobody signals.</summary>
    private static void ReleaseAfter(Exception exception)
    {
        _log?.Error($"[memory wait] the watcher failed ({exception.GetType().Name}: {exception.Message}): every pending wait is released");

        lock (Gate)
        {
            foreach (var state in Queues.Values)
            {
                state.ReleaseNow = true;
            }
        }
    }

    /// <summary>Signals the queue's last ticket and drops its pending waits.</summary>
    private static void SignalAll(QueueWaits state)
    {
        state.Pending.Clear();
        _ = ((delegate* unmanaged<nint, ulong, int>)ComObject.Slot(state.Fence, FenceSignalSlot))(state.Fence, state.Tickets);
        DebugLayer.FrameTimeline.WaitReleased(((XboxQueueObject*)state.Queue)->Number, state.Tickets);
    }

    /// <summary>Releases the queue's oldest waits that hold or timed out; <paramref name="waiting"/> becomes true when one is left.</summary>
    private static bool Release(QueueWaits state, ref bool waiting)
    {
        bool released = false;
        EndPresentHold(state);

        while (state.Pending.TryPeek(out var front))
        {
            bool met = front.Met();

            if (met && front.Ticket <= state.PresentTicket)
            {
                MemoryWaitReleases.MetPastPresent();
            }

            // A release (present, throttle, CPU block) only breaks a cycle: a wait whose writer is already on a queue
            // holds until that write lands, as on the console, or the reader runs on stale or half-written memory.
            if (!met && Environment.TickCount64 < front.Deadline && (!state.ReleaseNow || WriterInFlight(front)))
            {
                waiting = true;
                NoteStall(front);

                break;
            }

            if (!met && !state.ReleaseNow)
            {
                TimedOut(state, front);
                MemoryWaitReleases.Unmet(WaitRelease.Timeout, front.Pipeline);
            }
            else if (!met)
            {
                ReportUnmet(state, front);
                MemoryWaitReleases.Unmet(state.Reason, front.Pipeline);
            }

            Tabulate(state, front, met);
            state.Pending.Dequeue();
            released = true;

            if (!state.Pending.TryPeek(out var next) || next.Ticket != front.Ticket)
            {
                _ = ((delegate* unmanaged<nint, ulong, int>)ComObject.Slot(state.Fence, FenceSignalSlot))(state.Fence, front.Ticket);
                Interlocked.Increment(ref _watchedTickets);
                Interlocked.Add(ref _watchedMilliseconds, Environment.TickCount64 - (front.Deadline - TimeoutMilliseconds));
                DebugLayer.FrameTimeline.WaitReleased(((XboxQueueObject*)state.Queue)->Number, front.Ticket);
            }
        }

        state.ReleaseNow = false;

        return released;
    }

    /// <summary>
    /// Waits held past a present (<see cref="HoldPastPresent"/>) are released in this watch when
    /// <see cref="PresentReleases"/> says so; the hold ends then, and waits whose writer is in flight stay as after
    /// any release.
    /// </summary>
    private static void EndPresentHold(QueueWaits state)
    {
        if (state.ReleaseNow || !state.Pending.TryPeek(out var front) || front.Ticket > state.PresentTicket)
        {
            return;
        }

        long held = Environment.TickCount64 - state.PresentAt;

        if (!PresentReleases(held, SinceActivity(),Volatile.Read(ref _throttling) > 0))
        {
            return;
        }

        var reason = WaitRelease.Present;

        if (held >= PresentHoldMilliseconds)
        {
            reason = WaitRelease.PresentHold;
        }

        if (Keeps(reason))
        {
            return;
        }

        state.ReleaseNow = true;
        state.Reason = reason;
        state.PresentTicket = 0;
    }

    /// <summary>
    /// Whether a list that writes the wait's address a value that meets the wait is already submitted: then the wait
    /// is kept through a release, and counted once per release that kept it.
    /// </summary>
    private static bool WriterInFlight(in PendingWait wait)
    {
        if (!MemoryWaitWriters.Submitted(wait.Address, wait.Comparison, wait.Value, wait.Mask, out _))
        {
            return false;
        }

        MemoryWaitReleases.KeptForWriter();

        return true;
    }

    /// <summary>The wait's row in <see cref="MemoryWaitTable"/> as it leaves the queue.</summary>
    private static void Tabulate(QueueWaits state, in PendingWait wait, bool met)
    {
        int queue = ((XboxQueueObject*)state.Queue)->Number;
        var outcome = WaitOutcome.ReleasedUnmet;
        int writerQueue = NoQueue;

        if (MemoryWaitWriters.Submitted(wait.Address, wait.Comparison, wait.Value, wait.Mask, out var writer))
        {
            writerQueue = writer.Queue;
            outcome = Outcome(met, wait.WriterBefore, writer.Thread == wait.Thread);
        }
        else if (met)
        {
            outcome = WaitOutcome.MetWithoutWriter;
        }

        MemoryWaitTable.Ended(wait.Pipeline, queue, wait.Flags, wait.Address, outcome, writerQueue);
    }

    /// <summary>How a wait whose writer list is known ended.</summary>
    internal static WaitOutcome Outcome(bool met, bool writerBefore, bool sameThread)
    {
        if (!met)
        {
            return WaitOutcome.ReleasedUnmet;
        }

        if (writerBefore)
        {
            return WaitOutcome.WriterSubmittedBefore;
        }

        if (sameThread)
        {
            return WaitOutcome.WriterSubmittedAfter;
        }

        return WaitOutcome.WriterSubmittedAfterByAnotherThread;
    }

    /// <summary>
    /// A wait released before memory held, without <see cref="Heuristic"/> an error: the reader that waited runs on
    /// memory its writer has not written. The first <see cref="ReportedInFull"/> and each power of two are logged.
    /// </summary>
    private static void ReportUnmet(QueueWaits state, in PendingWait wait)
    {
        if (Heuristic)
        {
            return;
        }

        long count = Interlocked.Increment(ref _unmetReports);

        if (count <= ReportedInFull || (count & (count - 1)) == 0)
        {
            _log?.Error($"[memory wait] released unmet ({state.Reason}): {Describe(state, wait)}; {count} so far");
        }
    }

    /// <summary>The waiting queue and list, the cell and the value it needs, and the lists that write the cell.</summary>
    private static string Describe(QueueWaits state, in PendingWait wait)
    {
        int queue = ((XboxQueueObject*)state.Queue)->Number;
        long pending = Environment.TickCount64 - (wait.Deadline - TimeoutMilliseconds);

        return $"queue #{queue}'s list 0x{wait.List:x} ({QueueProgress.PipelineName(wait.Pipeline)}) has waited {pending} ms for 0x{wait.Address:x} (op {wait.Comparison}, flags {wait.Flags}) to reach 0x{wait.Value:x}, which holds 0x{wait.Current():x}; writers: {MemoryWaitWriters.Describe(wait.Address)}";
    }

    /// <summary>With the debug layer on: the queue that writes the wait's cell, for <see cref="DebugLayer.QueueHazards"/>.</summary>
    private static void NoteForHazards(in PendingWait wait)
    {
        int writerQueue = NoQueue;

        if (MemoryWaitWriters.Submitted(wait.Address, wait.Comparison, wait.Value, wait.Mask, out var writer))
        {
            writerQueue = writer.Queue;
        }

        DebugLayer.QueueHazards.Waited(writerQueue);
    }

    /// <summary>
    /// The number of the followed queue whose desktop queue is <paramref name="inner"/>; -1 when it is not one. Called
    /// from the debug layer's message callback, which runs under the layer's own lock, so it never takes
    /// <see cref="Gate"/>: a thread under Gate calls into the device (a queue Wait, a fence's Signal or completed
    /// value), and the two locks taken in turn stopped every queue in four debug-layer boots.
    /// </summary>
    public static int QueueNumber(nint inner)
    {
        foreach (nint queue in Volatile.Read(ref _followedQueues))
        {
            if (((XboxQueueObject*)queue)->Header.Inner == inner)
            {
                return ((XboxQueueObject*)queue)->Number;
            }
        }

        return NoQueue;
    }

    /// <summary>A queue whose submissions are followed (its shim fence exists, <see cref="ListSubmissions"/>); added once.</summary>
    public static void Follow(XboxQueueObject* queue)
    {
        lock (Gate)
        {
            if (!Followed.Contains((nint)queue))
            {
                Followed.Add((nint)queue);
                Volatile.Write(ref _followedQueues, [.. Followed]);
            }
        }
    }

    /// <summary>
    /// <paramref name="queue"/> was made to wait on the GPU for the queue whose shim fence is <paramref name="fence"/>
    /// to reach <paramref name="value"/> (a new recording of a list after its last run on another queue,
    /// <see cref="ListSubmissions"/>; a wait ordered after its writer, <see cref="AfterWriter"/>): an order between
    /// two queues that work can stand behind.
    /// </summary>
    public static void QueueWaitsFor(XboxQueueObject* queue, nint fence, ulong value)
    {
        lock (Gate)
        {
            if (!Edges.TryGetValue((nint)queue, out var edges))
            {
                edges = [];
                Edges.Add((nint)queue, edges);
            }

            // Only the waits the GPU has not passed can hold anything.
            edges.RemoveAll(static edge => Completed(edge.Fence) >= edge.Value);

            if (edges.Count < MaxEdges)
            {
                edges.Add(new QueueEdge(fence, value, Volatile.Read(ref queue->Signaled)));
            }
        }
    }

    /// <summary>
    /// The queues whose front wait starves <paramref name="queue"/>'s work up to <paramref name="value"/>: its own
    /// front wait when that work is behind it and no writer is submitted, else the wait that holds the writer on the
    /// queue the writer is on, and the same through a queue it was made to wait for (<see cref="QueueWaitsFor"/>).
    /// </summary>
    private static void Holders(nint queue, ulong value, List<QueueWaits> starved, int depth)
    {
        if (depth > MaxChain)
        {
            return;
        }

        if (Edges.TryGetValue(queue, out var edges))
        {
            foreach (var edge in edges)
            {
                if (Behind(edge.Mark, value) && Completed(edge.Fence) < edge.Value)
                {
                    HoldersBehind(edge.Fence, edge.Value, starved, depth + 1);
                }
            }
        }

        if (!Queues.TryGetValue(queue, out var state) || !state.Pending.TryPeek(out var front) || !Behind(front.Mark, value) || front.Met())
        {
            return;
        }

        if (MemoryWaitWriters.Submitted(front.Address, front.Comparison, front.Value, front.Mask, out var writer))
        {
            HoldersBehind(writer.QueueFence, writer.QueueValue, starved, depth + 1);
        }
        else if (!starved.Contains(state))
        {
            starved.Add(state);
        }
    }

    /// <summary><see cref="Holders(nint, ulong, List{QueueWaits}, int)"/> for the queue whose shim fence is <paramref name="fence"/>.</summary>
    private static void HoldersBehind(nint fence, ulong value, List<QueueWaits> starved, int depth)
    {
        foreach (nint queue in Followed)
        {
            if (fence != 0 && ((XboxQueueObject*)queue)->Fence == fence)
            {
                Holders(queue, value, starved, depth);
            }
        }
    }

    /// <summary>The queues with a starved wait that holds <paramref name="work"/> (under <see cref="Gate"/>).</summary>
    private static List<QueueWaits> Holders(AwaitedWork work)
    {
        var starved = new List<QueueWaits>();

        foreach (nint followed in Followed)
        {
            var queue = (XboxQueueObject*)followed;

            if (followed == work.Queue || (work.Inner != 0 && queue->Header.Inner == work.Inner) || (work.Fence != 0 && queue->Fence == work.Fence))
            {
                Holders(followed, work.Value, starved, 0);
            }
        }

        return starved;
    }

    private static ulong Completed(nint fence)
    {
        return ((delegate* unmanaged<nint, ulong>)ComObject.Slot(fence, GetCompletedValueSlot))(fence);
    }

    /// <summary>A queue's fence of segments (<see cref="SegmentRan"/>) and the last value signalled on it.</summary>
    private sealed class SegmentSignals(nint fence)
    {
        public nint Fence { get; } = fence;

        public ulong Signaled { get; set; }
    }

    /// <summary>A desktop queue Wait of ours on another queue's shim fence, issued when the waiting queue was submitted to <paramref name="Mark"/>.</summary>
    private readonly record struct QueueEdge(nint Fence, ulong Value, ulong Mark);

    /// <summary>
    /// Whether <paramref name="work"/> stands behind a wait only the CPU can end (unmet, no writer submitted): a
    /// thread of the shim's that would block on that work goes on instead (the present throttle, the swap chain's
    /// latency wait), as the writer may be what it submits next. Nothing is released.
    /// </summary>
    public static bool Starves(AwaitedWork work)
    {
        if (Heuristic)
        {
            return false;
        }

        lock (Gate)
        {
            return Holders(work).Count != 0;
        }
    }

    /// <summary>
    /// A thread is blocked in the shim on <paramref name="work"/> and cannot go on without it (called while it waits).
    /// When that work stands behind waits only the CPU can end and this is a cycle (<see cref="Cycle"/>), those waits
    /// are released, each an error logged with its lists; returns whether any was.
    /// </summary>
    public static bool CpuBlocked(AwaitedWork work, WaitRelease reason, string site)
    {
        if (Heuristic || !Cycle(Volatile.Read(ref _lastSubmitter) == Environment.CurrentManagedThreadId, SinceActivity(), PresentIdleMilliseconds))
        {
            return false;
        }

        int released = 0;

        lock (Gate)
        {
            foreach (var state in Holders(work))
            {
                state.ReleaseNow = true;
                state.Reason = reason;
                released++;
                _log?.Error($"[memory wait] a cycle of ours: thread {Environment.CurrentManagedThreadId} is blocked in the shim ({site}) behind a wait whose writer is not submitted; {Describe(state, state.Pending.Peek())}");
            }
        }

        if (released != 0)
        {
            Interlocked.Add(ref _releasedForCpu, released);
            Wake.Set();
        }

        return released != 0;
    }

    /// <summary>
    /// Whether a thread blocked in the shim behind a starved wait closes a cycle: it is the thread that submitted
    /// last (the game submits from one thread, so the writer cannot come while it is blocked), or no list was
    /// submitted for <paramref name="idleLimit"/> ms (the submitting thread waits for the blocked one).
    /// </summary>
    internal static bool Cycle(bool blockedThreadSubmittedLast, long idleMilliseconds, long idleLimit)
    {
        return blockedThreadSubmittedLast || idleMilliseconds >= idleLimit;
    }

    /// <summary>The calling thread submits a list or presents: it is the submitting thread, and the CPU is not blocked.</summary>
    [HotPath]
    public static void Submitting()
    {
        Volatile.Write(ref _lastSubmitter, Environment.CurrentManagedThreadId);
        Activity();
    }

    /// <summary>Every queue's pending waits, the front one with its lists (for a stall or a timeout).</summary>
    private static void LogPending(string prefix)
    {
        lock (Gate)
        {
            foreach (var state in Queues.Values)
            {
                if (state.Pending.TryPeek(out var front))
                {
                    _log?.Warn($"{prefix}{state.Pending.Count} pending; front: {Describe(state, front)}");
                }
            }
        }
    }

    /// <summary>A wait pending for <see cref="StallMilliseconds"/>: the first <see cref="StallDumps"/> such tickets dump every thread's stack.</summary>
    private static void NoteStall(in PendingWait wait)
    {
        long pending = Environment.TickCount64 - (wait.Deadline - TimeoutMilliseconds);

        if (pending >= StallMilliseconds && wait.Ticket != _lastStallTicket && _stallDumps < StallDumps)
        {
            _lastStallTicket = wait.Ticket;
            _stallToDump = wait.Address;
        }
    }

    private static void DumpStall()
    {
        ulong address = _stallToDump;
        _stallToDump = 0;
        _stallDumps++;
        _stacks ??= new Diagnostics.ThreadStacks(ShimContext.Runtime.Images, StallFrames);
        _log?.Warn($"[memory wait] 0x{address:x} still waited for after {StallMilliseconds} ms; writer: {MemoryWaitWriters.Describe(address)}; every queue's waits, then every thread:");
        LogPending("  [memory wait stall] ");

        if (_log is not null)
        {
            _stacks.Log(_log, "  [memory wait stall] ");
        }
    }

    /// <summary>
    /// A timeout is an error each time (the console's waits have none): the writer was never submitted, or stands
    /// behind this wait through an order of ours. The address is waited for again the next time.
    /// </summary>
    private static void TimedOut(QueueWaits state, in PendingWait wait)
    {
        long count = Interlocked.Increment(ref _timedOut);

        if (count <= ReportedInFull || (count & (count - 1)) == 0)
        {
            _log?.Error($"[memory wait] timed out after {TimeoutMilliseconds} ms, released unmet: {Describe(state, wait)}; {count} so far; every queue's waits:");
            LogPending("  [memory wait timeout] ");
        }
    }

    /// <summary>A wait to watch: the console address, its CPU address, the comparison and when it is released.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private record struct PendingWait(ulong Address, int Bytes, int Comparison, ulong Value, ulong Mask)
    {
        public nint Cpu;
        public ulong Ticket;
        public long Deadline;
        public nint Pipeline;

        /// <summary>The waiting list's wrapper, for reports.</summary>
        public nint List;

        /// <summary>The wait's flags, the thread that submitted the waiting list, and whether a writer was submitted by then.</summary>
        public uint Flags;
        public int Thread;
        public bool WriterBefore;

        /// <summary>How far the queue was submitted when the wait was deferred: its work after the wait comes later.</summary>
        public ulong Mark;

        /// <summary>
        /// Finds where the CPU reads the address; false when nothing readable is there. No VirtualQuery: in a large
        /// allocation one takes milliseconds (victory-gta6 measured about 8 ms in the game's 1.1 GB one), and every
        /// submission of a waiting list asks. A page in a mappable reservation must be mapped; other memory must be
        /// game memory the GPU sees (the address table, whose allocations are committed).
        /// </summary>
        public bool Resolve()
        {
            var physical = ShimContext.Runtime.XMemPhysical;
            Cpu = physical.CpuAddress((nint)Address);

            if (physical.IsReserved(Cpu))
            {
                return physical.IsMapped(Cpu);
            }

            return ShimContext.Runtime.D3D12X.GameMemory.TryFind(Address, out _);
        }

        /// <summary>
        /// The value now, read through the kernel (ReadProcessMemory on this process), which reports a page the game
        /// unmapped since <see cref="Resolve"/> instead of faulting: a fault in this managed code would reach the fault
        /// reporter's [UnmanagedCallersOnly] handler on a managed thread and end the process. False when unreadable.
        /// </summary>
        public readonly bool TryCurrent(out ulong value)
        {
            ulong read = 0;
            nuint done = 0;
            bool ok = Kernel32.ReadProcessMemory(Kernel32.GetCurrentProcess(), Cpu, &read, (nuint)Bytes, &done) != 0 && done == (nuint)Bytes;
            value = read;

            return ok;
        }

        /// <summary>The value now, 0 when unreadable (for reports).</summary>
        public readonly ulong Current()
        {
            _ = TryCurrent(out ulong value);

            return value;
        }

        /// <summary>Whether memory holds the value; unreadable memory counts as held (its writer is gone).</summary>
        public readonly bool Met()
        {
            if (!TryCurrent(out ulong value))
            {
                return true;
            }

            return MemoryComparison.Holds(Comparison, value, Value, Mask);
        }
    }

    /// <summary>One queue's fence, its last ticket and its waits in submission order.</summary>
    private sealed class QueueWaits(nint fence, nint queue)
    {
        public nint Fence { get; } = fence;

        /// <summary>The queue's wrapper (an <see cref="XboxQueueObject"/>).</summary>
        public nint Queue { get; } = queue;

        public ulong Tickets { get; set; }

        public Queue<PendingWait> Pending { get; } = new();

        /// <summary>Set by <see cref="ReleaseBehind"/>: the pending waits go at the next watch.</summary>
        public bool ReleaseNow { get; set; }

        /// <summary>Why <see cref="ReleaseNow"/> was set, counted for each wait not met by then.</summary>
        public WaitRelease Reason { get; set; }

        /// <summary>The last ticket pending at a present: waits up to it are held past that present (0: none).</summary>
        public ulong PresentTicket { get; set; }

        /// <summary>When the hold of the front wait past a present began (<see cref="Environment.TickCount64"/>).</summary>
        public long PresentAt { get; set; }
    }
}
