// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace FiveStar.Formats.Memory;

/// <summary>
/// A memory census as the loader writes it (<c>--memory-census</c>) and <c>fivestar memory census</c> reads it: a
/// text file, one record a line. <c>fivestar memory census 1</c>, then <c>at &lt;presents&gt; &lt;seconds&gt;</c>, the
/// <c>counters</c> line naming the columns, <c>A</c> lines (allocations) and <c>B</c> lines (blocks with any count),
/// addresses and flags in hex. Lines of another kind are skipped, so later versions can add some.
/// </summary>
public sealed class CensusFile
{
    public const string Magic = "fivestar memory census 1";

    private const int AllocationFields = 8;
    private const int BlockFixedFields = 3;
    private const int AtFields = 3;
    private const int SecondsField = 2;
    private const int BlockAllocationField = 2;
    private const int TicksFields = 2;
    private const int StorageFixedFields = 2;

    public CensusFile(long presents, double seconds, IReadOnlyList<CensusAllocation> allocations, IReadOnlyList<CensusBlock> blocks)
    {
        Presents = presents;
        Seconds = seconds;
        Allocations = allocations;
        Blocks = blocks;
    }

    /// <summary>Presents when it was written.</summary>
    public long Presents { get; }

    /// <summary>Seconds since the loader started when it was written.</summary>
    public double Seconds { get; }

    public IReadOnlyList<CensusAllocation> Allocations { get; }

    public IReadOnlyList<CensusBlock> Blocks { get; }

    /// <summary>The DirectStorage values at each write of the census so far, oldest first (<c>S</c> lines).</summary>
    public IReadOnlyList<CensusStorageRow> Storage { get; init; } = [];

    /// <summary>Stopwatch ticks per second of the machine that wrote it (<c>ticks</c>), for the times in <see cref="Storage"/>.</summary>
    public long TicksPerSecond { get; init; }

    /// <summary>The counter columns, in file order.</summary>
    public static IReadOnlyList<CensusCounter> Counters { get; } = Enum.GetValues<CensusCounter>();

    public void Write(TextWriter output)
    {
        output.WriteLine(Magic);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"at {Presents} {Seconds:0.0}"));
        output.WriteLine("counters " + string.Join(' ', Counters));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"ticks {TicksPerSecond}"));

        foreach (var row in Storage)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"S {row.Seconds:0.0} {string.Join(' ', row.Values.Select(v => v.ToString(CultureInfo.InvariantCulture)))}"));
        }

        foreach (var a in Allocations)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"A {a.Id} {a.Base:x} {a.Size:x} {a.Kind} {a.AllocationType:x} {a.XMemFlags:x} {a.Protect:x}"));
        }

        foreach (var block in Blocks)
        {
            output.Write(string.Create(CultureInfo.InvariantCulture, $"B {block.Address:x} {block.Allocation}"));

            foreach (uint count in block.Counts)
            {
                output.Write(' ');
                output.Write(count.ToString(CultureInfo.InvariantCulture));
            }

            output.WriteLine();
        }
    }

    /// <summary>Reads a census; throws <see cref="InvalidDataException"/> when the first line is not <see cref="Magic"/>.</summary>
    public static CensusFile Read(TextReader input)
    {
        if (input.ReadLine() != Magic)
        {
            throw new InvalidDataException("not a memory census (the first line differs)");
        }

        long presents = 0;
        double seconds = 0;
        long ticks = 0;

        var allocations = new List<CensusAllocation>();
        var blocks = new List<CensusBlock>();
        var storage = new List<CensusStorageRow>();
        string? line;

        while ((line = input.ReadLine()) is not null)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (fields.Length == AtFields && fields[0] == "at")
            {
                presents = long.Parse(fields[1], CultureInfo.InvariantCulture);
                seconds = double.Parse(fields[SecondsField], CultureInfo.InvariantCulture);
            }
            else if (fields.Length == TicksFields && fields[0] == "ticks")
            {
                ticks = long.Parse(fields[1], CultureInfo.InvariantCulture);
            }
            else
            {
                ParseRecord(fields, allocations, blocks, storage);
            }
        }

        return new CensusFile(presents, seconds, allocations, blocks) { TicksPerSecond = ticks, Storage = storage };
    }

    private static void ParseRecord(string[] fields, List<CensusAllocation> allocations, List<CensusBlock> blocks, List<CensusStorageRow> storage)
    {
        if (fields.Length == AllocationFields && fields[0] == "A")
        {
            allocations.Add(ParseAllocation(fields));
        }
        else if (fields.Length == BlockFixedFields + Counters.Count && fields[0] == "B")
        {
            blocks.Add(ParseBlock(fields));
        }
        else if (fields.Length == StorageFixedFields + StorageMetrics.Count && fields[0] == "S")
        {
            var values = fields[StorageFixedFields..].Select(text => long.Parse(text, CultureInfo.InvariantCulture)).ToArray();
            storage.Add(new CensusStorageRow(double.Parse(fields[1], CultureInfo.InvariantCulture), values));
        }
    }

    private static CensusAllocation ParseAllocation(string[] fields)
    {
        int field = 1;
        int id = int.Parse(fields[field++], CultureInfo.InvariantCulture);
        ulong start = Hex(fields[field++]);
        ulong size = Hex(fields[field++]);
        string kind = fields[field++];

        uint type = (uint)Hex(fields[field++]);
        ulong flags = Hex(fields[field++]);
        uint protect = (uint)Hex(fields[field]);

        return new CensusAllocation(id, start, size, kind, type, flags, protect);
    }

    private static CensusBlock ParseBlock(string[] fields)
    {
        var counts = new uint[Counters.Count];

        for (int i = 0; i < counts.Length; i++)
        {
            counts[i] = uint.Parse(fields[BlockFixedFields + i], CultureInfo.InvariantCulture);
        }

        return new CensusBlock(Hex(fields[1]), int.Parse(fields[BlockAllocationField], CultureInfo.InvariantCulture), counts);
    }

    private static ulong Hex(string text)
    {
        return ulong.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }
}
