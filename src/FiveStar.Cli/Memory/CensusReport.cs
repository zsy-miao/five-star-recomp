// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Formats.Memory;

namespace FiveStar.Cli.Memory;

/// <summary>
/// A memory census as tables: the bytes per use (<see cref="CensusUses"/>) over the whole census, per allocation its
/// blocks by use and its counts, and the blocks leading each counter.
/// </summary>
internal sealed class CensusReport
{
    private const double Mebibyte = 1 << 20;
    private const string Indent = "  ";

    /// <summary>The counters whose leading blocks are listed.</summary>
    private static readonly CensusCounter[] Leading = [CensusCounter.CpuRead, CensusCounter.CpuWrite, CensusCounter.GpuWrite, CensusCounter.Unreported, CensusCounter.LoaderAccess];

    private static readonly CensusUse[] Uses = Enum.GetValues<CensusUse>();

    private readonly CensusFile _census;
    private readonly Dictionary<int, CensusAllocation> _allocations;

    public CensusReport(CensusFile census)
    {
        _census = census;
        _allocations = census.Allocations.ToDictionary(a => a.Id);
    }

    public void Write(TextWriter output, int top)
    {
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"memory census at present {_census.Presents}, {_census.Seconds:0} s: {_census.Blocks.Count} blocks with counts, {_census.Allocations.Count} allocations"));
        output.WriteLine();
        WriteUses(output);
        output.WriteLine();
        WriteAllocations(output, top);

        output.WriteLine();
        new StorageReport(_census).Write(output);

        foreach (var counter in Leading)
        {
            output.WriteLine();
            WriteTop(output, counter, top);
        }
    }

    private CensusAllocation? AllocationOf(CensusBlock block)
    {
        return _allocations.GetValueOrDefault(block.Allocation);
    }

    private static string MiB(double bytes)
    {
        return (bytes / Mebibyte).ToString("0", CultureInfo.InvariantCulture);
    }

    private void WriteUses(TextWriter output)
    {
        var table = new TextTable("use", "MiB", "blocks", "with textures", "unreported");

        foreach (var group in _census.Blocks.GroupBy(b => CensusUses.Of(b, AllocationOf(b))).OrderBy(g => g.Key))
        {
            int blocks = group.Count();
            table.Row(group.Key, MiB(blocks * (double)CensusBlock.Bytes), blocks, group.Count(b => b[CensusCounter.Textures] > 0), group.Sum(b => (long)b[CensusCounter.Unreported]));
        }

        output.WriteLine("bytes by use");
        table.Write(output, Indent);
    }

    private void WriteAllocations(TextWriter output, int top)
    {
        var table = new TextTable([
            "id", "base", "MiB", "kind", "protect", "flags", "blocks", .. Uses.Select(use => use.ToString()),
            .. Sums.Select(counter => counter.ToString())]);

        foreach (var group in _census.Blocks.GroupBy(b => b.Allocation).OrderByDescending(g => g.Count()).Take(top))
        {
            var allocation = _allocations.GetValueOrDefault(group.Key);
            var uses = group.GroupBy(b => CensusUses.Of(b, allocation)).ToDictionary(g => g.Key, g => g.Count());
            table.Row([
                group.Key, .. Describe(allocation), group.Count(), .. Uses.Select(use => (object)uses.GetValueOrDefault(use)),
                .. Sums.Select(counter => (object)group.Sum(b => (long)b[counter]))]);
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"the {top} allocations with the most blocks counted (flags: wc write-combined, ro GPU read-only)"));
        table.Write(output, Indent);
    }

    /// <summary>The counters summed per allocation.</summary>
    private static readonly CensusCounter[] Sums = [CensusCounter.CpuWrite, CensusCounter.CpuRead, CensusCounter.GpuRead, CensusCounter.GpuWrite, CensusCounter.StorageWrite, CensusCounter.Remap, CensusCounter.Unreported];

    private static object[] Describe(CensusAllocation? allocation)
    {
        if (allocation is null)
        {
            return ["(none)", string.Empty, string.Empty, string.Empty, string.Empty];
        }

        return [$"x{allocation.Base:x}", MiB(allocation.Size), allocation.Kind, $"x{allocation.Protect:x}", Flags(allocation)];
    }

    /// <summary>"wc" when write-combined, else "--"; then ",ro" when GPU read-only, else ",rw".</summary>
    private static string Flags(CensusAllocation allocation)
    {
        string cache = "--";
        string gpu = ",rw";

        if (allocation.IsWriteCombined)
        {
            cache = "wc";
        }

        if (allocation.IsGpuReadOnly)
        {
            gpu = ",ro";
        }

        return cache + gpu;
    }

    private void WriteTop(TextWriter output, CensusCounter counter, int top)
    {
        var leading = _census.Blocks.Where(b => b[counter] > 0).OrderByDescending(b => b[counter]).Take(top).ToList();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"blocks by {counter} ({_census.Blocks.Count(b => b[counter] > 0)} with any)"));

        foreach (var block in leading)
        {
            var counts = CensusFile.Counters.Where(c => block[c] > 0).Select(c => string.Create(CultureInfo.InvariantCulture, $"{c}={block[c]}"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{Indent}x{block.Address:x} alloc {block.Allocation} {CensusUses.Of(block, AllocationOf(block))}: {string.Join(' ', counts)}"));
        }
    }
}
