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
}
