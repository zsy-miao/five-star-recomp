// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Diagnostics;

/// <summary>
/// How long a Sleep(1) lasts in this process now, for the sample line: the game waits on fences and its render thread
/// in Sleep(1) loops, which take 15.6 ms each without the 1 ms timer resolution (<see cref="Host.ConsoleTimers"/>), and
/// Windows 11 may drop that resolution for a hidden window. Timer resolution is per process, so this thread's sleeps
/// last as long as the game's.
/// </summary>
internal static unsafe class SleepProbe
{
    private const int Sleeps = 50;
    private const double HundredNanosecondsPerMillisecond = 10_000;

    /// <summary>"Sleep(1) took a mean M ms (longest L) over 50; timer interval now T ms".</summary>
    public static string Measure()
    {
        double total = 0;
        double longest = 0;

        for (int i = 0; i < Sleeps; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Thread.Sleep(1);
            double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            total += milliseconds;
            longest = Math.Max(longest, milliseconds);
        }

        uint maximum = 0;
        uint minimum = 0;
        uint current = 0;
        _ = Ntdll.NtQueryTimerResolution(&maximum, &minimum, &current);

        return string.Create(CultureInfo.InvariantCulture, $"Sleep(1) took a mean {total / Sleeps:F2} ms (longest {longest:F2}) over {Sleeps}; timer interval now {current / HundredNanosecondsPerMillisecond:F2} ms");
    }
}
