// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Memory;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Diagnostics;

/// <summary>
/// The stability report's sweep for invariant I4: the 64 KiB pages in the range of the write guards
/// (<see cref="WriteGuards"/>) that were mapped read-write and are read-only now although their guard bit is clear.
/// The guards arm a page bit first and disarm it protection first, so such a page is one a fault left behind or one
/// somebody else protected: a write there is not the guards' to let through by right. A view the game mapped
/// read-only is left out: it was never the guards' to protect. One walk of the range with VirtualQueryEx, at most
/// every <see cref="Interval"/>.
/// </summary>
internal sealed unsafe class GuardSweep
{
    /// <summary>The header's low and span fields (<see cref="WriteGuards.HeaderStart"/>).</summary>
    private const int LowOffset = 8;
    private const int SpanOffset = 16;

    /// <summary>The protection bits without the modifiers (PAGE_GUARD, PAGE_NOCACHE, PAGE_WRITECOMBINE).</summary>
    private const uint ProtectionMask = 0xFF;

    private const ulong PageBytes = 0x10000;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private long _last;
    private long _at = long.MinValue;

    /// <summary>The read-only pages without a guard bit at the last sweep; null while no page is guarded.</summary>
    public long? Unmarked()
    {
        if (!WriteGuards.Enabled || !WriteGuards.Ready)
        {
            return null;
        }

        lock (_gate)
        {
            long now = Environment.TickCount64;

            if (_at == long.MinValue || now - _at >= (long)Interval.TotalMilliseconds)
            {
                ulong low = *(ulong*)(WriteGuards.HeaderStart + LowOffset);
                ulong span = *(ulong*)(WriteGuards.HeaderStart + SpanOffset);
                _last = Count(low, span, WriteGuards.Guarded);
                _at = now;
            }

            return _last;
        }
    }

    /// <summary>
    /// The committed 64 KiB pages, mapped read-write and read-only now, in [<paramref name="low"/>,
    /// <paramref name="low"/> + <paramref name="span"/>) for which <paramref name="guarded"/> is false.
    /// </summary>
    public static long Count(ulong low, ulong span, Func<nint, bool> guarded)
    {
        nint process = Kernel32.GetCurrentProcess();
        ulong address = low;
        ulong end = low + span;
        long count = 0;
        MemoryBasicInformation info;

        while (address < end && Kernel32.VirtualQueryEx(process, (nint)address, &info, (nuint)sizeof(MemoryBasicInformation)) != 0)
        {
            ulong regionEnd = Math.Min(end, (ulong)info.BaseAddress + info.RegionSize);

            if (info.State == Win32Constants.MemCommit && info.Protect == Win32Constants.PageReadOnly
                && (info.AllocationProtect & ProtectionMask) == Win32Constants.PageReadWrite)
            {
                for (ulong page = address & ~(PageBytes - 1); page < regionEnd; page += PageBytes)
                {
                    if (!guarded((nint)page))
                    {
                        count++;
                    }
                }
            }

            address = (ulong)info.BaseAddress + info.RegionSize;
        }

        return count;
    }
}
