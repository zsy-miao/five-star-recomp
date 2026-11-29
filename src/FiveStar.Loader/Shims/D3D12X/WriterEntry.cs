// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>One recorded bottom-of-pipe write of <see cref="WriterHistory"/>.</summary>
internal struct WriterEntry
{
    /// <summary>The list wrapper that recorded the write; 0 for none.</summary>
    public nint List;

    /// <summary>When it was recorded (a Stopwatch timestamp).</summary>
    public long At;

    public ulong Value;

    /// <summary>4 or 8.</summary>
    public int Bytes;

    /// <summary>Known to have been submitted: the list recorded again after a submission that followed this write.</summary>
    public bool Submitted;

    /// <summary>Which recording of the list wrote it (<see cref="ListMemoryWaits.Recording"/>).</summary>
    public int Recording;

    /// <summary>The segment of its list the write was recorded in (<see cref="ListSegments"/>): the list is cut at its waits.</summary>
    public int Segment;

    /// <summary>
    /// The fence, and its value, that is reached once the write's segment has run on its queue: the queue's shim fence
    /// for a list without waits (<see cref="ListSubmissions"/>), else the queue's fence of segments
    /// (<see cref="MemoryWaits.SegmentRan"/>), signalled after each segment, so a later wait of the same list does not
    /// stand between the write and the fence. 0 until the list is submitted.
    /// </summary>
    public nint Fence;
    public ulong FenceValue;

    /// <summary>The shim fence of the queue the list was submitted to and the value its whole submission ends at.</summary>
    public nint QueueFence;
    public ulong QueueValue;
}
