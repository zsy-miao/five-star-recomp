// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using FiveStar.Formats.Memory;

namespace FiveStar.Loader.Memory;

/// <summary>
/// With <c>--memory-census</c>: the GPU accesses a list names at record time with its pipeline bound (root CBV, SRV and
/// UAV addresses, vertex buffers, indirect arguments and counts), counted per pipeline and game allocation, so the slow
/// passes' buffers have a name and a home. Views written into descriptor heaps are not tied to a draw and are not
/// counted here. Written next to the census as <c>&lt;census&gt;.passes.txt</c>.
/// </summary>
internal sealed class CensusPasses
{
    /// <summary>Allocations listed per pipeline, most accesses first.</summary>
    private const int AllocationsShown = 6;

    /// <summary>Game instructions listed with their guarded reads, most first.</summary>
    private const int ReadsShown = 60;

    private const int ReadSlot = 0;
    private const int WriteSlot = 1;
    private const int ByteSlot = 2;
    private const int Slots = 3;

    private readonly ConcurrentDictionary<(nint Pipeline, int Allocation), long[]> _counts = new();
    private readonly ConcurrentDictionary<(ulong Rip, int Allocation), long[]> _reads = new();
    private readonly CensusAllocations _allocations;
    private List<CensusAllocation> _ranges = [];

    public CensusPasses(CensusAllocations allocations)
    {
        _allocations = allocations;
    }

    /// <summary>One access of <paramref name="pipeline"/> at CPU address <paramref name="address"/>.</summary>
    public void Add(nint pipeline, ulong address, ulong bytes, bool write)
    {
        long[] counts = _counts.GetOrAdd((pipeline, Allocation(address)), static _ => new long[Slots]);
        int slot = ReadSlot;

        if (write)
        {
            slot = WriteSlot;
        }

        Interlocked.Increment(ref counts[slot]);
        Interlocked.Add(ref counts[ByteSlot], (long)bytes);
    }

    /// <summary>A guarded read by the game's instruction at <paramref name="rip"/> of <paramref name="address"/>.</summary>
    public void CpuRead(ulong rip, ulong address)
    {
        long[] counts = _reads.GetOrAdd((rip, Allocation(address)), static _ => new long[1]);
        Interlocked.Increment(ref counts[0]);
    }

    /// <summary>The report: per pipeline (by its passes' name), its accesses by allocation, most first; then the game's guarded reads by instruction.</summary>
    public string Report(Func<nint, string> name)
    {
        var text = new StringBuilder(Pipelines(name));
        var ranges = _allocations.Snapshot();
        text.AppendLine("CPU reads by game instruction (guard hits):");

        foreach (var entry in _reads.OrderByDescending(e => e.Value[0]).Take(ReadsShown))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"0x{entry.Key.Rip:x} {Describe(ranges, entry.Key.Allocation)} {entry.Value[0]}");
        }

        return text.ToString();
    }

    private string Pipelines(Func<nint, string> name)
    {
        var ranges = _allocations.Snapshot();
        var byName = _counts
            .GroupBy(entry => name(entry.Key.Pipeline), StringComparer.Ordinal)
            .Select(group => (Name: group.Key, Total: group.Sum(e => e.Value[ReadSlot] + e.Value[WriteSlot]), Entries: group.ToList()))
            .OrderByDescending(group => group.Total);
        var text = new StringBuilder();

        foreach (var (pipeline, total, entries) in byName)
        {
            text.Append(CultureInfo.InvariantCulture, $"{pipeline}: {total} accesses");
            var top = entries
                .GroupBy(e => e.Key.Allocation)
                .Select(g => (Allocation: g.Key, Reads: g.Sum(e => e.Value[ReadSlot]), Writes: g.Sum(e => e.Value[WriteSlot]), Bytes: g.Sum(e => e.Value[ByteSlot])))
                .OrderByDescending(g => g.Reads + g.Writes)
                .Take(AllocationsShown);

            foreach (var (allocation, reads, writes, bytes) in top)
            {
                text.Append(CultureInfo.InvariantCulture, $"; {Describe(ranges, allocation)} {reads} reads {writes} writes {bytes} bytes named");
            }

            text.AppendLine();
        }

        return text.ToString();
    }

    private static string Describe(List<CensusAllocation> ranges, int allocation)
    {
        if (allocation < 0 || allocation >= ranges.Count)
        {
            return "[outside every allocation]";
        }

        var range = ranges[allocation];

        return string.Create(CultureInfo.InvariantCulture, $"[#{range.Id} 0x{range.Base:x} 0x{range.Size:x} {range.Kind} protect 0x{range.Protect:x}]");
    }

    /// <summary>The census allocation holding <paramref name="address"/> (-1 for none), from a copy of the list renewed when it grew.</summary>
    private int Allocation(ulong address)
    {
        var ranges = Volatile.Read(ref _ranges);

        if (ranges.Count != _allocations.Count)
        {
            ranges = _allocations.Snapshot();
            Volatile.Write(ref _ranges, ranges);
        }

        return CensusAllocations.Find(ranges, address);
    }
}
