// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>How a block of game memory is used, as far as a census saw (<see cref="CensusUses.Of"/>).</summary>
public enum CensusUse
{
    /// <summary>Nothing counted but the scans themselves.</summary>
    Idle,

    /// <summary>The CPU writes it and was never seen reading it; the GPU may read or write it: a home in video memory the CPU writes through the BAR.</summary>
    CpuToGpu,

    /// <summary>Only the GPU was seen using it (the CPU was watched and neither read nor wrote): video memory.</summary>
    GpuOnly,

    /// <summary>The game's CPU reads it: system memory, where the CPU reads at full speed.</summary>
    CpuReads,

    /// <summary>Used, but its CPU reads could not be watched (no guard was armed on it) and the game did not declare it write-combined.</summary>
    ReadsUnknown,
}
