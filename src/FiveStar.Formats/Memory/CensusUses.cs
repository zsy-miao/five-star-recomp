// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>
/// The rule that turns a block's counts into a <see cref="CensusUse"/>. A block counts as read by the CPU only when a
/// guard saw the game read it; when no guard was ever armed on it (memory the game commits is write-watched, which
/// sees writes only), its reads are unknown unless the game declared the memory write-combined, as it does for data
/// it does not read back (a CPU read of write-combined memory is slow on the console too).
/// </summary>
public static class CensusUses
{
    public static CensusUse Of(CensusBlock block, CensusAllocation? allocation)
    {
        bool cpuWrites = block[CensusCounter.CpuWrite] > 0 || block[CensusCounter.Map] > 0;
        bool gpuUses = block[CensusCounter.GpuRead] > 0 || block[CensusCounter.GpuWrite] > 0 || block[CensusCounter.StorageWrite] > 0;

        if (block[CensusCounter.CpuRead] > 0)
        {
            return CensusUse.CpuReads;
        }

        if (!cpuWrites && !gpuUses && block[CensusCounter.Textures] == 0)
        {
            return CensusUse.Idle;
        }

        bool readsSeen = block[CensusCounter.Armed] > 0 || (allocation is not null && allocation.IsWriteCombined);

        if (!readsSeen)
        {
            return CensusUse.ReadsUnknown;
        }

        if (cpuWrites)
        {
            return CensusUse.CpuToGpu;
        }

        return CensusUse.GpuOnly;
    }
}
