// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>Where a block of game memory should live on a PC, by its allocation's class and its use (<see cref="CensusHomes"/>).</summary>
public enum CensusHome
{
    /// <summary>Nothing uses it: no home needed beyond the address space.</summary>
    None,

    /// <summary>Video memory the CPU writes through the BAR, mapped at the game's address (a GPU upload heap).</summary>
    VideoThroughBar,

    /// <summary>Video memory the CPU does not reach (a default heap); its CPU pages only reserved.</summary>
    VideoOnly,

    /// <summary>System memory imported in place: the CPU reads it at full speed, the GPU reads it over the bus.</summary>
    SystemInPlace,

    /// <summary>Texture bytes: a desktop texture holds the detiled copy the GPU samples; the block itself stays system memory.</summary>
    DesktopTexture,
}
