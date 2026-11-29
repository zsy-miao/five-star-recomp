// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>
/// The home of a census block (docs/physical-memory.md, Homes by attribute). What the game declared at allocation
/// decides first: write-combined memory is not read by the CPU, so it lives in video memory behind the BAR whatever the
/// census saw. Then the use the census counted: texture bytes have a desktop texture, memory only the GPU touched needs
/// no CPU page, and everything the CPU reads, or whose reads could not be watched, stays in system memory.
/// </summary>
public static class CensusHomes
{
    public static CensusHome Of(CensusBlock block, CensusAllocation? allocation)
    {
        var use = CensusUses.Of(block, allocation);

        if (use == CensusUse.Idle)
        {
            return CensusHome.None;
        }

        if (allocation is not null && allocation.IsWriteCombined)
        {
            return CensusHome.VideoThroughBar;
        }

        if (block[CensusCounter.Textures] > 0)
        {
            return CensusHome.DesktopTexture;
        }

        if (use == CensusUse.GpuOnly)
        {
            return CensusHome.VideoOnly;
        }

        return CensusHome.SystemInPlace;
    }

    /// <summary>
    /// The class an allocation's flags declare, in words: where its pages come from, how the CPU caches it and what the
    /// GPU may do; "(none)" for a block outside every allocation.
    /// </summary>
    public static string Class(CensusAllocation? allocation)
    {
        if (allocation is null)
        {
            return "(none)";
        }

        if (allocation.Kind == "alias")
        {
            return "alias, GPU addresses only";
        }

        string cache = "cached";

        if (allocation.IsWriteCombined)
        {
            cache = "write-combined";
        }
        else if (allocation.IsCoherent)
        {
            cache = "cached coherent";
        }

        string gpu = "no GPU access declared";

        if (allocation.IsGpuReadOnly)
        {
            gpu = "GPU read-only";
        }
        else if (allocation.IsGpuWritable)
        {
            gpu = "GPU read-write";
        }

        return $"{allocation.Kind}, {cache}, {gpu}";
    }
}
