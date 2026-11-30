// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.DebugLayer;

namespace FiveStar.Loader.Shims.D3D12X.Present;

/// <summary>
/// The present and frame-pacing slots: queue slot 32 (PresentX) and device slots 78 to 81 (SetFrameIntervalX,
/// ScheduleFrameEventX, WaitFrameEventX, GetFrameStatisticsX; docs/d3d12x-present.md).
/// </summary>
internal static unsafe class PresentSlots
{
    public const int PresentSlot = 32;
    public const int SetFrameIntervalSlot = 78;
    public const int ScheduleFrameEventSlot = 79;
    public const int WaitFrameEventSlot = 80;

    /// <summary>Binds the five slots on the device and queue vtables.</summary>
    public static void Bind(XboxObjects objects)
    {
        delegate* unmanaged<XboxObject*, uint, PresentPlane*, uint*, int> present = &PresentX;
        delegate* unmanaged<XboxObject*, nint, uint, uint, uint, int> interval = &SetFrameInterval;
        delegate* unmanaged<XboxObject*, uint, uint, nint, uint, int> schedule = &ScheduleFrameEvent;
        delegate* unmanaged<XboxObject*, uint, uint, nint, uint, ulong*, int> wait = &WaitFrameEvent;
        delegate* unmanaged<XboxObject*, ulong, uint, uint*, FrameStatisticsEntry*, int> statistics = &GetFrameStatistics;

        objects.SetHandler(XboxInterfaceKind.CommandQueue, PresentSlot, (nint)present);
        objects.SetHandler(XboxInterfaceKind.Device, SetFrameIntervalSlot, (nint)interval);
        objects.SetHandler(XboxInterfaceKind.Device, ScheduleFrameEventSlot, (nint)schedule);
        objects.SetHandler(XboxInterfaceKind.Device, WaitFrameEventSlot, (nint)wait);
        objects.SetHandler(XboxInterfaceKind.Device, FrameStatistics.Slot, (nint)statistics);
    }

    /// <summary>Queue slot 32: (plane count, planes, parameters).</summary>
    [HotPath]
    [UnmanagedCallersOnly]
    public static int PresentX(XboxObject* self, uint count, PresentPlane* planes, uint* parameters)
    {
        try
        {
            var d3d12x = ShimContext.Runtime.D3D12X;
            FrameTimeline.Presented(d3d12x.Presenter.Presents);
            long timeline = FrameTimeline.Begin();

            if (count > 0 && planes != null)
            {
                d3d12x.Pacer.Presented(planes->Token);
            }

            FrameTimeline.Span(timeline, "frame pacer");
            long waits = FrameTimeline.Begin();
            MemoryWaits.Submitting();

            // A present does nothing to the memory waits, as on the console. With --release-waits one is not kept
            // across a present for long (victory-gta6 forces its held work there); it goes once submissions stop
            // (MemoryWaits.HoldPastPresent).
            if (!MemoryWaits.KeepAtPresent)
            {
                MemoryWaits.ReleaseAll(WaitRelease.Present);
            }

            FrameTimeline.Span(waits, "memory waits at present");
            long throttle = FrameTimeline.Begin();
            d3d12x.FrameThrottle.Presented();
            FrameTimeline.Span(throttle, "present throttle");

            long called = Stopwatch.GetTimestamp();
            var presenter = d3d12x.Presenter;
            long presenting = FrameTimeline.Begin();
            int hr = presenter.Present(self->Inner, count, planes, parameters);
            FrameTimeline.Span(presenting, "Presenter.Present");

            if (count > 0 && planes != null)
            {
                d3d12x.FrameStatistics.Record(planes->Token, count, called, presenter.QueuedAt, presenter.FlippedAt, Stopwatch.GetTimestamp());
            }

            FrameTimeline.Span(timeline, "PresentX", presenter.Presents);

            return hr;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "PresentSlots.PresentX");

            return HResult.Fail;
        }
    }

    /// <summary>
    /// Device slot 78: (null, interval in µs, period, flags 0). The game takes the interval from a table of refresh
    /// multiples (0x1461ece60: 16667, 33333, 50000, 66667 at 60 Hz; half at 120 Hz) at 0x14247abd8.
    /// </summary>
    [UnmanagedCallersOnly]
    public static int SetFrameInterval(XboxObject* self, nint output, uint length, uint period, uint flags)
    {
        try
        {
            ShimContext.Runtime.Log.Detail($"  [d3d12_xs] ID3D12Device.X::Slot78 SetFrameInterval(output 0x{output:x}, length {length}, period {period}, flags 0x{flags:x}) -> S_OK");
            ShimContext.Runtime.D3D12X.Pacer.SetInterval(length, period);

            return HResult.Ok;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "PresentSlots.SetFrameInterval");

            return HResult.Fail;
        }
    }

    /// <summary>Device slot 79: (event type, offset in µs from the origin, null, flags 0); the game schedules types 0 and 2.</summary>
    [UnmanagedCallersOnly]
    public static int ScheduleFrameEvent(XboxObject* self, uint type, uint offset, nint output, uint flags)
    {
        try
        {
            ShimContext.Runtime.Log.Detail($"  [d3d12_xs] ID3D12Device.X::Slot79 ScheduleFrameEvent(type {type}, offset {offset}, output 0x{output:x}, flags 0x{flags:x}) -> S_OK");
            ShimContext.Runtime.D3D12X.Pacer.Schedule(type, offset);

            return HResult.Ok;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "PresentSlots.ScheduleFrameEvent");

            return HResult.Fail;
        }
    }

    /// <summary>Device slot 80: (event type, timeout in ms, null parameters, flags, UINT64* token in/out).</summary>
    [HotPath]
    [UnmanagedCallersOnly]
    public static int WaitFrameEvent(XboxObject* self, uint type, uint timeout, nint parameters, uint flags, ulong* token)
    {
        try
        {
            long timeline = FrameTimeline.Begin();
            int waited = ShimContext.Runtime.D3D12X.Pacer.Wait(type, timeout, flags, token);
            FrameTimeline.Span(timeline, "WaitFrameEvent", type);

            return waited;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "PresentSlots.WaitFrameEvent");

            return HResult.Fail;
        }
    }

    /// <summary>
    /// Device slot 81: (token, statistics types, UINT* count in/out, entries); see <see cref="FrameStatistics"/>.
    /// </summary>
    [UnmanagedCallersOnly]
    public static int GetFrameStatistics(XboxObject* self, ulong token, uint types, uint* count, FrameStatisticsEntry* entries)
    {
        try
        {
            var statistics = ShimContext.Runtime.D3D12X.FrameStatistics;
            long answered = statistics.Answered;
            int hr = statistics.Read(token, types, count, entries);

            if (statistics.Asked == 1 || (answered == 0 && statistics.Answered == 1))
            {
                LogCall(token, types, count, hr);
            }

            return hr;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "PresentSlots.GetFrameStatistics");

            return HResult.Fail;
        }
    }

    /// <summary>The first call of slot 81, and the first that found its token's present.</summary>
    private static void LogCall(ulong token, uint types, uint* count, int hr)
    {
        var statistics = ShimContext.Runtime.D3D12X.FrameStatistics;
        uint entries = 0;

        if (count != null)
        {
            entries = *count;
        }

        ShimContext.Runtime.Log.Info($"  [d3d12_xs] ID3D12Device.X::Slot81 GetFrameStatistics(token {token}, types 0x{types:x}) -> {HResult.Format(hr)}, {entries} entries (call {statistics.Asked}, {statistics.Answered} answered)");
    }
}
