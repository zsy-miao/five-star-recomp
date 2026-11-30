// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X.Present;

/// <summary>
/// Device slot 81 (GetFrameStatisticsX): (frame token, the kinds of statistics wanted, UINT* entry count in/out,
/// <see cref="FrameStatisticsEntry"/>* entries). Once a frame (0x1424826a0) the game asks, for the token it presented
/// four frames earlier, for render, present and display statistics (0x11100) with room for 6 entries. Of a present
/// entry of plane 0 it keeps the queue time, of a display entry of plane 0 the flip time, both as performance-counter
/// values next to its own; nothing else is read. A present is recorded here with its token: the times are performance
/// counter values (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>). Render statistics are not measured and
/// not returned; a token not held (too old, never presented) returns no entry.
/// </summary>
internal sealed unsafe class FrameStatistics
{
    public const int Slot = 81;

    /// <summary>D3D12XBOX_FRAME_STATISTICS_TYPE values.</summary>
    public const uint PresentType = 0x1000;
    public const uint DisplayType = 0x10000;

    /// <summary>Presents held; the game asks four presents back.</summary>
    private const int Held = 16;

    private readonly Presented[] _presents = new Presented[Held];
    private readonly Lock _gate = new();
    private long _asked;
    private long _answered;

    /// <summary>Calls of the slot so far.</summary>
    public long Asked => Interlocked.Read(ref _asked);

    /// <summary>Calls that found their token's present.</summary>
    public long Answered => Interlocked.Read(ref _answered);

    /// <summary>A present of <paramref name="planes"/> planes with <paramref name="token"/>; queued and flipped are 0 when nothing was shown.</summary>
    public void Record(ulong token, uint planes, long called, long queued, long flipped, long returned)
    {
        if (token == 0)
        {
            return;
        }

        lock (_gate)
        {
            _presents[(int)(token % Held)] = new Presented(token, planes, called, queued, flipped, returned);
        }
    }

    /// <summary>The slot: fills up to *<paramref name="count"/> entries for <paramref name="token"/> and stores how many.</summary>
    public int Read(ulong token, uint types, uint* count, FrameStatisticsEntry* entries)
    {
        if (count == null || (*count > 0 && entries == null))
        {
            return HResult.InvalidArgument;
        }

        Interlocked.Increment(ref _asked);
        uint room = *count;
        uint written = 0;
        Presented present;

        lock (_gate)
        {
            present = _presents[(int)(token % Held)];
        }

        if (token != 0 && present.Token == token)
        {
            Interlocked.Increment(ref _answered);

            if ((types & PresentType) != 0 && written < room)
            {
                entries[written++] = PresentEntry(present);
            }

            if ((types & DisplayType) != 0 && present.Flipped != 0 && written < room)
            {
                entries[written++] = DisplayEntry(present);
            }
        }

        *count = written;

        return HResult.Ok;
    }

    /// <summary>The present entry of plane 0.</summary>
    private static FrameStatisticsEntry PresentEntry(Presented present)
    {
        return new FrameStatisticsEntry
        {
            Type = PresentType,
            PlaneCount = (byte)present.Planes,
            ViewCount = 1,
            CallTime = present.Called,
            QueueTime = present.Queued,
            ReturnTime = present.Returned,
        };
    }

    /// <summary>The display entry of plane 0.</summary>
    private static FrameStatisticsEntry DisplayEntry(Presented present)
    {
        return new FrameStatisticsEntry
        {
            Type = DisplayType,
            VSyncTime = present.Flipped,
            FlipTime = present.Flipped,
        };
    }

    private readonly record struct Presented(ulong Token, uint Planes, long Called, long Queued, long Flipped, long Returned);
}
