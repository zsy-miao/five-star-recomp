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
        WriteClasses(output);

        output.WriteLine();
        WriteHomes(output);
        output.WriteLine();
        WriteUnknown(output);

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

    /// <summary>The classes the game declared at allocation against the uses counted, in MiB; then what the GPU wrote of each.</summary>
    private void WriteClasses(TextWriter output)
    {
        var table = new TextTable(["class (pages from, CPU cache, GPU access)", "protect", "MiB", .. Uses.Select(use => use.ToString()), "GPU-written", "textures"]);

        foreach (var group in _census.Blocks.GroupBy(b => (Class: CensusHomes.Class(AllocationOf(b)), Protect: AllocationOf(b)?.Protect ?? 0)).OrderByDescending(g => g.Count()))
        {
            var uses = group.GroupBy(b => CensusUses.Of(b, AllocationOf(b))).ToDictionary(g => g.Key, g => g.Count());
            table.Row([
                group.Key.Class, $"x{group.Key.Protect:x}", Blocks(group.Count()), .. Uses.Select(use => (object)Blocks(uses.GetValueOrDefault(use))),
                Blocks(group.Count(b => b[CensusCounter.GpuWrite] > 0)), Blocks(group.Count(b => b[CensusCounter.Textures] > 0))]);
        }

        output.WriteLine("MiB by allocation class and use (blocks with a count)");
        table.Write(output, Indent);
    }

    /// <summary>The home each used block would get (<see cref="CensusHomes"/>), with what the GPU writes and the CPU reads of it.</summary>
    private void WriteHomes(TextWriter output)
    {
        var table = new TextTable("home", "MiB", "GPU-written", "CPU read seen", "reads unknown");

        foreach (var group in _census.Blocks.GroupBy(b => CensusHomes.Of(b, AllocationOf(b))).OrderBy(g => g.Key))
        {
            table.Row(
                group.Key,
                Blocks(group.Count()),
                Blocks(group.Count(b => b[CensusCounter.GpuWrite] > 0)),
                Blocks(group.Count(b => b[CensusCounter.CpuRead] > 0)),
                Blocks(group.Count(b => CensusUses.Of(b, AllocationOf(b)) == CensusUse.ReadsUnknown)));
        }

        output.WriteLine("MiB by home");
        table.Write(output, Indent);
    }

    /// <summary>Why the reads of the <see cref="CensusUse.ReadsUnknown"/> blocks are unknown, and what each part holds.</summary>
    private void WriteUnknown(TextWriter output)
    {
        var table = new TextTable("reads unknown because", "MiB", "textures", "CPU-written", "GPU-read", "GPU-written", "storage-written only");
        var unknown = _census.Blocks.Where(b => CensusUses.Of(b, AllocationOf(b)) == CensusUse.ReadsUnknown);

        foreach (var group in unknown.GroupBy(b => Why(AllocationOf(b))).OrderByDescending(g => g.Count()))
        {
            table.Row(
                group.Key,
                Blocks(group.Count()),
                Blocks(group.Count(b => b[CensusCounter.Textures] > 0)),
                Blocks(group.Count(b => b[CensusCounter.CpuWrite] > 0)),
                Blocks(group.Count(b => b[CensusCounter.GpuRead] > 0)),
                Blocks(group.Count(b => b[CensusCounter.GpuWrite] > 0)),
                Blocks(group.Count(b => b[CensusCounter.StorageWrite] > 0 && b[CensusCounter.CpuWrite] == 0 && b[CensusCounter.GpuRead] == 0 && b[CensusCounter.GpuWrite] == 0)));
        }

        output.WriteLine("reads unknown, by cause (MiB)");
        table.Write(output, Indent);
    }

    /// <summary>Why no CPU read could be seen in a block of <paramref name="allocation"/>.</summary>
    private static string Why(CensusAllocation? allocation)
    {
        if (allocation is null)
        {
            return "outside every allocation (not followed)";
        }

        if (allocation.Kind == "commit")
        {
            return $"committed memory takes no guard once imported ({CensusHomes.Class(allocation)})";
        }

        return $"its pages were never armed ({CensusHomes.Class(allocation)})";
    }

    /// <summary>The MiB of <paramref name="blocks"/> blocks.</summary>
    private static string Blocks(int blocks)
    {
        return MiB(blocks * (double)CensusBlock.Bytes);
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
