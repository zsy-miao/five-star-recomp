// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>
/// What the memory census counts for each 64 KiB block of game memory (the columns of a census file, in this order).
/// Every count is of events, not bytes.
/// </summary>
public enum CensusCounter
{
    /// <summary>Write-watch scans that found a page of the block written by the CPU, or guard hits that were writes.</summary>
    CpuWrite,

    /// <summary>Guard hits that were reads, by the game's code.</summary>
    CpuRead,

    /// <summary>Guard hits by the loader's own code (texture fills, memory waits, copies): not the game's.</summary>
    LoaderAccess,

    /// <summary>GPU reads named at record time: CBVs, SRVs, vertex and index buffers, indirect arguments, copy sources, memory waits.</summary>
    GpuRead,

    /// <summary>GPU writes named at record time: UAVs, copy destinations, bottom-of-pipe writes.</summary>
    GpuWrite,

    /// <summary>DirectStorage requests that wrote into the block.</summary>
    StorageWrite,

    /// <summary>Times the frame mapped at the block changed (map, remap, unmap).</summary>
    Remap,

    /// <summary>Resource Maps that returned an address in the block.</summary>
    Map,

    /// <summary>Textures registered over the block (made, not live: the game makes about 250,000 over memory it reuses).</summary>
    Textures,

    /// <summary>Texture pages in the block whose bytes changed without any reported write (found only by a view check).</summary>
    Unreported,

    /// <summary>Times the block was armed with a guard (its CPU reads and writes could be seen).</summary>
    Armed,

    /// <summary>Write-watch scans that covered the block (its CPU writes could be seen).</summary>
    Watched,
}
