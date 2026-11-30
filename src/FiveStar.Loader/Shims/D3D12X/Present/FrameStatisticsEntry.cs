// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace FiveStar.Loader.Shims.D3D12X.Present;

/// <summary>
/// One entry of device slot 81 (<see cref="FrameStatistics"/>), 56 bytes: the kind of statistics, then the union of
/// their records. Only the present and display fields the loader fills are named; the game walks the entries with a
/// stride of 56 and reads the times at +0x18.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = Size)]
internal struct FrameStatisticsEntry
{
    public const int Size = 56;

    /// <summary>The kind: <see cref="FrameStatistics.PresentType"/> or <see cref="FrameStatistics.DisplayType"/>.</summary>
    [FieldOffset(0x00)]
    public uint Type;

    /// <summary>The plane the entry is about; 0 is the one the game reads.</summary>
    [FieldOffset(0x08)]
    public byte PlaneIndex;

    /// <summary>Present: the planes of the present.</summary>
    [FieldOffset(0x09)]
    public byte PlaneCount;

    /// <summary>Present: the views of the present.</summary>
    [FieldOffset(0x0A)]
    public byte ViewCount;

    /// <summary>Present: when the game called the present.</summary>
    [FieldOffset(0x10)]
    public long CallTime;

    /// <summary>Present: when the frame was queued for the display (the game keeps it).</summary>
    [FieldOffset(0x18)]
    public long QueueTime;

    /// <summary>Present: when the present returned to the game.</summary>
    [FieldOffset(0x20)]
    public long ReturnTime;

    /// <summary>Display: the vertical sync the frame was shown at.</summary>
    [FieldOffset(0x10)]
    public long VSyncTime;

    /// <summary>Display: when the frame was flipped to the screen (the game keeps it).</summary>
    [FieldOffset(0x18)]
    public long FlipTime;
}
