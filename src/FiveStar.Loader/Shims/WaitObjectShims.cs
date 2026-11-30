// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims;

/// <summary>
/// The game's events and semaphores, seen for <see cref="WaitObjects"/> (<c>--watch-hang</c>): creation, signals,
/// resets, closes and waits on one or several objects pass through to kernel32 unchanged. The loader removes these shims unless the hang
/// watch is on (<see cref="Names"/>), so a normal run calls kernel32 directly.
/// </summary>
internal static unsafe partial class WaitObjectShims
{
    /// <summary>WAIT_FAILED.</summary>
    private const uint WaitFailed = 0xFFFFFFFF;

    /// <summary>CREATE_EVENT_MANUAL_RESET.</summary>
    private const uint ManualResetFlag = 1;

    /// <summary>MAXIMUM_WAIT_OBJECTS: the most handles one wait takes.</summary>
    private const uint MaximumWaitObjects = 64;

    /// <summary>The shims, as "module!symbol" for <see cref="ShimTable.Disable"/>.</summary>
    public static readonly string[] Names =
    [
        "*!CreateEventW", "*!CreateEventA", "*!CreateEventExW", "*!CreateSemaphoreW", "*!CreateSemaphoreExW", "*!SetEvent",
        "*!ReleaseSemaphore", "*!CloseHandle", "*!WaitForSingleObject", "*!WaitForSingleObjectEx", "*!ResetEvent",
        "*!WaitForMultipleObjects",
    ];

    [Shim("*", "CreateEventW", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static nint CreateEventW(nint security, int manualReset, int initialState, char* name)
    {
        try
        {
            nint handle = Kernel32.CreateEventW(security, manualReset, initialState, name);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());
            WaitObjects.Created(handle, EventKind(manualReset));

            return handle;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.CreateEventW");

            return default;
        }
    }

    [Shim("*", "CreateEventA", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static nint CreateEventA(nint security, int manualReset, int initialState, byte* name)
    {
        try
        {
            nint handle = Kernel32.CreateEventA(security, manualReset, initialState, name);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());
            WaitObjects.Created(handle, EventKind(manualReset));

            return handle;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.CreateEventA");

            return default;
        }
    }

    [Shim("*", "CreateEventExW", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static nint CreateEventExW(nint security, char* name, uint flags, uint access)
    {
        try
        {
            nint handle = Kernel32.CreateEventExW(security, name, flags, access);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());
            WaitObjects.Created(handle, EventKind((int)(flags & ManualResetFlag)));

            return handle;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.CreateEventExW");

            return default;
        }
    }

    [Shim("*", "CreateSemaphoreW", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static nint CreateSemaphoreW(nint security, int initial, int maximum, char* name)
    {
        try
        {
            nint handle = Kernel32.CreateSemaphoreW(security, initial, maximum, name);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());
            WaitObjects.Created(handle, $"semaphore (initial {initial}, maximum {maximum})");

            return handle;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.CreateSemaphoreW");

            return default;
        }
    }

    [Shim("*", "CreateSemaphoreExW")]
    [UnmanagedCallersOnly]
    private static nint CreateSemaphoreExW(nint security, int initial, int maximum, char* name, uint flags, uint access)
    {
        try
        {
            nint handle = Kernel32.CreateSemaphoreExW(security, initial, maximum, name, flags, access);
            WaitObjects.Created(handle, $"semaphore (initial {initial}, maximum {maximum})");

            return handle;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.CreateSemaphoreExW");

            return default;
        }
    }

    [Shim("*", "SetEvent", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static int SetEvent(nint handle)
    {
        try
        {
            WaitObjects.Signaled(handle);
            int done = Kernel32.SetEvent(handle);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());

            return done;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.SetEvent");

            return default;
        }
    }

    [Shim("*", "ReleaseSemaphore", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static int ReleaseSemaphore(nint handle, int count, int* previous)
    {
        try
        {
            WaitObjects.Signaled(handle);
            int done = Kernel32.ReleaseSemaphore(handle, count, previous);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());

            return done;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.ReleaseSemaphore");

            return default;
        }
    }

    [Shim("*", "CloseHandle", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static int CloseHandle(nint handle)
    {
        try
        {
            WaitObjects.Closed(handle);
            int done = Kernel32.CloseHandle(handle);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());

            return done;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.CloseHandle");

            return default;
        }
    }

    [Shim("*", "WaitForSingleObject", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static uint WaitForSingleObject(nint handle, uint milliseconds)
    {
        try
        {
            return Wait(handle, milliseconds, 0);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.WaitForSingleObject");

            return WaitFailed;
        }
    }

    [Shim("*", "WaitForSingleObjectEx", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static uint WaitForSingleObjectEx(nint handle, uint milliseconds, int alertable)
    {
        try
        {
            return Wait(handle, milliseconds, alertable);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.WaitForSingleObjectEx");

            return WaitFailed;
        }
    }

    private static uint Wait(nint handle, uint milliseconds, int alertable)
    {
        WaitObjects.Waiting(handle, milliseconds);
        long timeline = D3D12X.DebugLayer.FrameTimeline.Begin();
        uint result = Kernel32.WaitForSingleObjectEx(handle, milliseconds, alertable);
        D3D12X.DebugLayer.FrameTimeline.Span(timeline, "game WaitForSingleObject", handle);
        ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());
        WaitObjects.Done(handle, result);

        return result;
    }

    [Shim("*", "ResetEvent", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static int ResetEvent(nint handle)
    {
        try
        {
            WaitObjects.Reset(handle);
            int done = Kernel32.ResetEvent(handle);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());

            return done;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.ResetEvent");

            return default;
        }
    }

    [Shim("*", "WaitForMultipleObjects", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static uint WaitForMultipleObjects(uint count, nint* handles, int waitAll, uint milliseconds)
    {
        try
        {
            var span = new ReadOnlySpan<nint>(handles, (int)Math.Min(count, MaximumWaitObjects));
            WaitObjects.WaitingOnSeveral(span, waitAll != 0, milliseconds);

            long timeline = D3D12X.DebugLayer.FrameTimeline.Begin();
            uint result = Kernel32.WaitForMultipleObjects(count, handles, waitAll, milliseconds);
            D3D12X.DebugLayer.FrameTimeline.Span(timeline, "game WaitForMultipleObjects", count);
            ShimContext.Runtime.LastError.Set(Marshal.GetLastPInvokeError());
            WaitObjects.DoneOnSeveral(span, waitAll != 0, result);

            return result;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "WaitObjectShims.WaitForMultipleObjects");

            return WaitFailed;
        }
    }

    private static string EventKind(int manualReset)
    {
        if (manualReset != 0)
        {
            return "manual-reset event";
        }

        return "auto-reset event";
    }
}
