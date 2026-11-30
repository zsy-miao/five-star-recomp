// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.DebugLayer;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The console runs a closed command list again while its previous submission is still executing: the game records
/// a few lists once at device creation (X slots 131 and 132, 0x142478ba4) and submits one of them with every present
/// (0x142482660). The desktop does not allow that (the debug layer drops the submission, error #553), so each queue
/// signals a fence of its own after every submission, each list remembers that value, and a list still in flight
/// is waited for on the CPU before it runs again.
/// <para>
/// A list reset since that submission runs a new recording, which the desktop allows while the last one still runs
/// (the recording lives in its allocator, which the game recycles only once the GPU is done). The game recycles its
/// lists that way, and the CPU wait was most of the world frame's submit path (w98: 90-570 ms a frame, the GPU idle
/// 544-812 ms of 874-1457). The loader's own per-list buffers belong to the recording that read them (the indirect
/// buffers are pooled by its fence), so the new recording waits for nothing, on any queue.
/// </para>
/// </summary>
internal static unsafe class ListSubmissions
{
    /// <summary>ID3D12Fence::GetCompletedValue; ID3D12CommandQueue::Signal (d3d12.h).</summary>
    private const int GetCompletedValueSlot = 8;
    private const int QueueSignalSlot = 14;

    /// <summary>ID3D12Device::CreateFence.</summary>
    private const int CreateFenceSlot = 36;

    private static readonly Guid FenceIid = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");

    private const long LongWaitMilliseconds = 100;
    private const long LongWaitsLogged = 16;

    private static long _waits;
    private static long _leftOut;
    private static long _newRecordings;
    private static long _longWaits;

    /// <summary>
    /// Whether the recording of <paramref name="list"/> (a wrapper) holds nothing but cache flushes: the lists the
    /// game records at device creation hold two (0x142478440), which are barriers on no resource here and order only
    /// what their own list records. Such a list does nothing on the desktop, so a submission of it while its last run
    /// is still queued is left out instead of waited for (the desktop refuses to run a list again before the queue
    /// has passed its last run, debug-layer error #553, also when the queue would keep the two runs in order).
    /// </summary>
    internal static bool OnlyOrders(nint list)
    {
        var waits = ListMemoryWaits.Of((XboxObject*)list);
        var activity = ListActivity.Of((XboxObject*)list);
        int work = activity->Draws + activity->Dispatches + activity->Indirect + waits->Writes + waits->Count;

        return work == 0 && waits->Flushes != 0 && ListSegments.Of((XboxObject*)list)->Commands == waits->Flushes;
    }

    /// <summary>Whether this submission of <paramref name="list"/> is left out (<see cref="OnlyOrders"/>); asked once per submission.</summary>
    [HotPath]
    public static bool LeftOut(nint list)
    {
        var submission = ListSubmission.Of(list);

        if (submission->LeftOut == 0)
        {
            return false;
        }

        submission->LeftOut = 0;

        return true;
    }

    /// <summary>The waits for lists' previous runs, for the sample line and the device's summary.</summary>
    public static string Summary =>
        $"{Interlocked.Read(ref _waits)} submissions waited on the CPU for the list's previous run ({Interlocked.Read(ref _leftOut)} more left out: lists of cache flushes only); {Interlocked.Read(ref _newRecordings)} new recordings submitted while the last one ran";

    /// <summary>
    /// Before a submission to <paramref name="queue"/>: when the previous run of <paramref name="list"/> (a wrapper) has
    /// not finished, a new recording runs without waiting for it, and the same recording blocks until it has.
    /// </summary>
    [HotPath]
    public static void WaitIfRunning(nint list, XboxQueueObject* queue)
    {
        var submission = ListSubmission.Of(list);
        nint fence = submission->Fence;

        if (fence == 0 || Completed(fence) >= submission->Value)
        {
            return;
        }

        // A new recording runs while the last one is still queued: what the loader keeps per list belongs to the
        // recording that read it (the indirect buffers are pooled by its fence), so no queue waits for the other.
        if (submission->ResetSince != 0)
        {
            Interlocked.Increment(ref _newRecordings);

            return;
        }

        if (OnlyOrders(list))
        {
            Interlocked.Increment(ref _leftOut);
            submission->LeftOut = 1;

            return;
        }

        Interlocked.Increment(ref _waits);
        long mark = Present.FrameLog.Start();
        long start = Environment.TickCount64;
        MemoryWaits.ReleaseBehind(fence);

        CpuBlock.Wait(fence, submission->Value, WaitRelease.CpuBlock, "a list submitted again while its last run is queued");
        long waited = Environment.TickCount64 - start;
        Present.FrameLog.AddListWait(mark);

        if (waited >= LongWaitMilliseconds && Interlocked.Increment(ref _longWaits) <= LongWaitsLogged)
        {
            WarnLongWait(list, waited);
        }
    }

    private static void WarnLongWait(nint list, long waited)
    {
        ShimContext.Runtime.Log.Warn($"[d3d12_xs] submitting list 0x{list:x} waited {waited} ms on the CPU for its previous run (thread {Environment.CurrentManagedThreadId})");
    }

    /// <summary>After a submission: signals the queue's fence and records the value in every wrapped list.</summary>
    [HotPath]
    public static void Submitted(XboxQueueObject* queue, nint* lists, uint count, XboxObjects objects)
    {
        if (queue->Fence == 0 && !CreateFence(queue, objects.DesktopDevice))
        {
            return;
        }

        ulong value = Interlocked.Increment(ref queue->Signaled);
        nint inner = queue->Header.Inner;
        _ = ((delegate* unmanaged<nint, nint, ulong, int>)ComObject.Slot(inner, QueueSignalSlot))(inner, queue->Fence, value);
        DebugLayer.FrameTimeline.QueueEvent(queue->Number, "signal", (long)value);

        for (uint i = 0; i < count; i++)
        {
            nint list = lists[i];

            if (list != 0 && objects.Unwrap(list) != list)
            {
                *ListSubmission.Of(list) = new ListSubmission { Fence = queue->Fence, Value = value };
                MemoryWaitWriters.Ran(list, queue->Fence, value);
                GpuTimestamps.Submitted(queue, list, value);
                GpuBreadcrumbs.Submitted(list, queue->Fence, value, (int)i);
            }
        }

        QueueProgress.Executed(queue, lists, count, value, objects);

        if (Diagnostics.KernelGraphicsCalls.GaveUpOnThisThread())
        {
            GaveUp(queue->Number, value, lists, count);
        }

        GpuTimings.Executed(queue->Number, inner, queue->Fence, value, new ReadOnlySpan<nint>(lists, (int)count));
    }

    /// <summary><c>--d3dkmt-watch</c>: the device was marked as in error on this thread during the submission just made.</summary>
    private static void GaveUp(int queue, ulong value, nint* lists, uint count)
    {
        ShimContext.Runtime.Log.Error($"[d3dkmt] the device was given up inside the ExecuteCommandLists of queue #{queue}'s execute #{value} ({count} lists, the first 0x{lists[0]:x}): see it in the queue report");
    }

    private static ulong Completed(nint fence)
    {
        return ((delegate* unmanaged<nint, ulong>)ComObject.Slot(fence, GetCompletedValueSlot))(fence);
    }

    private static bool CreateFence(XboxQueueObject* queue, nint device)
    {
        if (device == 0)
        {
            return false;
        }

        Guid iid = FenceIid;
        nint fence = 0;
        int hr = ((delegate* unmanaged<nint, ulong, int, Guid*, nint*, int>)ComObject.Slot(device, CreateFenceSlot))(device, 0, 0, &iid, &fence);

        if (HResult.Failed(hr))
        {
            return false;
        }

        queue->Fence = fence;
        RetireWaits.Register(queue);
        MemoryWaits.Follow(queue);
        ShimContext.Runtime.D3D12X.FrameThrottle.Follow(queue);

        return true;
    }
}
