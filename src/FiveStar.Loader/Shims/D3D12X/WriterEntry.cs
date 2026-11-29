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

    /// <summary>
    /// The shim fence of the queue the list was submitted to and the value it reaches once that submission has run
    /// (<see cref="ListSubmissions"/>); 0 until the list is submitted.
    /// </summary>
    public nint Fence;
    public ulong FenceValue;

    /// <summary>
    /// The submission held memory waits of its own: its fence may be reached long after this write, behind a wait
    /// whose writer waits for this one, so a reader is not made to wait for the fence.
    /// </summary>
    public bool Waits;
}
