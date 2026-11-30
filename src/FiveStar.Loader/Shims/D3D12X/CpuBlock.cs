// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// A CPU wait of the shim's for GPU work, which the console does not have: its calls return at once. While the thread
/// waits, <see cref="MemoryWaits.CpuBlocked"/> is asked every <see cref="SliceMilliseconds"/> whether the work stands
/// behind a memory wait whose writer only the CPU can still submit (a cycle of ours, broken there and logged).
/// </summary>
internal static unsafe class CpuBlock
{
    /// <summary>How long the thread sleeps between two looks at the waits.</summary>
    public const uint SliceMilliseconds = 2;

    /// <summary>ID3D12Fence::GetCompletedValue and ::SetEventOnCompletion (d3d12.h).</summary>
    private const int GetCompletedValueSlot = 8;
    private const int SetEventOnCompletionSlot = 9;

    /// <summary>WAIT_OBJECT_0 (winbase.h).</summary>
    private const uint WaitObject0 = 0;

    [ThreadStatic]
    private static nint _event;

    /// <summary>
    /// Blocks until the queue's shim fence <paramref name="fence"/> (<see cref="ListSubmissions"/>) reaches
    /// <paramref name="value"/>, or the device is removed (the fence then reads all ones).
    /// </summary>
    public static void Wait(nint fence, ulong value, WaitRelease reason, string site)
    {
        if (Completed(fence) >= value)
        {
            return;
        }

        if (_event == 0)
        {
            _event = Kernel32.CreateEventW(0, 0, 0, null);
        }

        long timeline = DebugLayer.FrameTimeline.Begin();
        var work = AwaitedWork.BehindFence(fence, value);
        _ = ((delegate* unmanaged<nint, ulong, nint, int>)ComObject.Slot(fence, SetEventOnCompletionSlot))(fence, value, _event);
        using var wait = BlockingWaits.Enter(site);

        // The event is this thread's and each wait ends with it signalled (the value reached, or the device removed).
        while (Present.PresentNative.WaitForSingleObject(_event, SliceMilliseconds) != WaitObject0)
        {
            _ = MemoryWaits.CpuBlocked(work, reason, site);
        }

        DebugLayer.FrameTimeline.Span(timeline, site, (long)value);
    }

    private static ulong Completed(nint fence)
    {
        return ((delegate* unmanaged<nint, ulong>)ComObject.Slot(fence, GetCompletedValueSlot))(fence);
    }
}
