// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Every kind of memory wait the game made, counted (<see cref="MemoryWaits"/>): the waiting list's pipeline and queue,
/// the wait's flags (which engines of the console's command processor it holds), where the cell is, and how the wait
/// ended (<see cref="WaitOutcome"/>) with the queue of the list that wrote the cell. It answers which passes order
/// themselves through waits, and whether a writer is ever submitted after its waiter.
/// </summary>
internal static class MemoryWaitTable
{
    /// <summary>The image the game's own cells are in ends below this address; a cell above is in a record on the heap.</summary>
    private const ulong ImageEnd = 0x1_5000_0000;

    private const int Shown = 24;

    private static readonly ConcurrentDictionary<WaitKind, WaitCells> Rows = new();

    /// <summary>Waits that ended as <paramref name="outcome"/> so far.</summary>
    public static long Count(WaitOutcome outcome)
    {
        long count = 0;

        foreach (var (kind, waits) in Rows)
        {
            if (kind.Outcome == outcome)
            {
                count += waits.Count;
            }
        }

        return count;
    }

    /// <summary>A wait of the list whose last pipeline is <paramref name="pipeline"/> ended.</summary>
    public static void Ended(nint pipeline, int queue, uint flags, ulong address, WaitOutcome outcome, int writerQueue)
    {
        var kind = new WaitKind(pipeline, queue, flags, address < ImageEnd, outcome, writerQueue);
        Rows.AddOrUpdate(kind, static (_, cell) => new WaitCells(1, cell, cell), static (_, cells, cell) => new WaitCells(cells.Count + 1, Math.Min(cells.First, cell), Math.Max(cells.Last, cell)), address);
    }

    /// <summary>The <see cref="Shown"/> most frequent kinds, one a line.</summary>
    public static string[] Lines()
    {
        var rows = Rows.ToArray().OrderByDescending(row => row.Value.Count).Take(Shown);

        return [.. rows.Select(row => Line(row.Key, row.Value))];
    }

    /// <summary>Waits by outcome, for the sample line.</summary>
    public static string Summary
    {
        get
        {
            var text = new StringBuilder("wait table:");

            foreach (var outcome in Enum.GetValues<WaitOutcome>())
            {
                text.Append(CultureInfo.InvariantCulture, $" {Count(outcome)} {outcome},");
            }

            text.Append(CultureInfo.InvariantCulture, $" {Rows.Count} kinds");

            return text.ToString();
        }
    }

    private static string Line(WaitKind kind, WaitCells cells)
    {
        string cell = "a record's cell";

        if (kind.ImageCell)
        {
            cell = "a cell of the game's image";
        }

        string writer = "no writer list known";

        if (kind.WriterQueue >= 0)
        {
            writer = string.Create(CultureInfo.InvariantCulture, $"writer on queue #{kind.WriterQueue}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"x{cells.Count} {QueueProgress.PipelineName(kind.Pipeline)} on queue #{kind.Queue}, flags {kind.Flags}, {cell} (0x{cells.First:x} to 0x{cells.Last:x}): {kind.Outcome}, {writer}");
    }

    /// <summary>One row's count and the lowest and highest cell address waited on.</summary>
    private readonly record struct WaitCells(long Count, ulong First, ulong Last);

    /// <summary>One row's key.</summary>
    private readonly record struct WaitKind(nint Pipeline, int Queue, uint Flags, bool ImageCell, WaitOutcome Outcome, int WriterQueue);
}
