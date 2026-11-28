// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>One 64 KiB block of game memory and its counts (<see cref="CensusCounter"/> order).</summary>
/// <param name="Address">The block's first console address (CPU side: a GPU-only alias is counted at its CPU page).</param>
/// <param name="Allocation">The <see cref="CensusAllocation.Id"/> it lies in; -1 when none is known.</param>
/// <param name="Counts">One count per counter.</param>
public sealed record CensusBlock(ulong Address, int Allocation, uint[] Counts)
{
    /// <summary>The block size: the console's physical page.</summary>
    public const ulong Bytes = 0x10000;

    /// <summary>The count of <paramref name="counter"/>.</summary>
    public uint this[CensusCounter counter] => Counts[(int)counter];
}
