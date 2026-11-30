// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Formats.Memory;

namespace FiveStar.Loader.Memory;

/// <summary>
/// The game memory ranges the census follows, in the order the game made them. The game frees its own allocations
/// with its VirtualFree, which the loader does not see, so a later range over the same addresses takes them.
/// </summary>
internal sealed class CensusAllocations
{
    private readonly object _gate = new();
    private readonly List<CensusAllocation> _all = [];
    private int _count;

    /// <summary>Notes a range the game reserved or committed.</summary>
    public void Add(ulong start, ulong size, string kind, uint allocationType, ulong xmemFlags, uint protect)
    {
        if (start == 0 || size == 0)
        {
            return;
        }

        lock (_gate)
        {
            _all.Add(new CensusAllocation(_all.Count, start, size, kind, allocationType, xmemFlags, protect));
            Volatile.Write(ref _count, _all.Count);
        }
    }

    /// <summary>How many ranges there are; read without the lock.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>The ranges so far.</summary>
    public List<CensusAllocation> Snapshot()
    {
        lock (_gate)
        {
            return [.. _all];
        }
    }

    /// <summary>The newest range of <paramref name="ranges"/> holding <paramref name="address"/>; -1 for none.</summary>
    public static int Find(List<CensusAllocation> ranges, ulong address)
    {
        for (int i = ranges.Count - 1; i >= 0; i--)
        {
            if (address - ranges[i].Base < ranges[i].Size)
            {
                return ranges[i].Id;
            }
        }

        return -1;
    }
}
