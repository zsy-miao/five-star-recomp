// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>
/// A range of game memory the census follows: an XMem reservation (its pages are sections) or memory the game
/// committed itself, with the flags it asked for (docs/physical-memory.md has their meaning).
/// </summary>
/// <param name="Id">The allocation's number in its file; blocks name it.</param>
/// <param name="Base">The first console address.</param>
/// <param name="Size">Its bytes.</param>
/// <param name="Kind">Where its pages come from: <c>pages</c> (XMem frames), <c>alias</c> (a GPU-only alias of pages), <c>commit</c>.</param>
/// <param name="AllocationType">The game's allocationType.</param>
/// <param name="XMemFlags">The game's xmemFlags.</param>
/// <param name="Protect">The game's protection, with the PAGE_GRAPHICS_* and cache bits.</param>
public sealed record CensusAllocation(int Id, ulong Base, ulong Size, string Kind, uint AllocationType, ulong XMemFlags, uint Protect)
{
    /// <summary>winnt.h PAGE_WRITECOMBINE: the game declared it does not read this memory with the CPU.</summary>
    public const uint WriteCombine = 0x400;

    /// <summary>PAGE_GRAPHICS_READONLY, PAGE_GRAPHICS_EXECUTE_READ: the GPU may only read it.</summary>
    public const uint GraphicsReadOnly = 0x1000;
    public const uint GraphicsExecuteRead = 0x8000;

    /// <summary>Whether the CPU writes it through write combining (no CPU reads expected).</summary>
    public bool IsWriteCombined => (Protect & WriteCombine) != 0;

    /// <summary>PAGE_GRAPHICS_READWRITE, PAGE_GRAPHICS_EXECUTE_READWRITE: the GPU may write it.</summary>
    public const uint GraphicsReadWrite = 0x2000;
    public const uint GraphicsExecuteReadWrite = 0x10000;

    /// <summary>PAGE_GRAPHICS_COHERENT: CPU-cached memory the GPU sees without a flush.</summary>
    public const uint GraphicsCoherent = 0x20000;

    /// <summary>Whether the game declared the GPU may write it.</summary>
    public bool IsGpuWritable => (Protect & (GraphicsReadWrite | GraphicsExecuteReadWrite)) != 0;

    /// <summary>Whether the game declared it CPU-cached and coherent with the GPU.</summary>
    public bool IsCoherent => (Protect & GraphicsCoherent) != 0;

    /// <summary>Whether the game declared the GPU only reads it.</summary>
    public bool IsGpuReadOnly => (Protect & (GraphicsReadOnly | GraphicsExecuteRead)) != 0;
}
