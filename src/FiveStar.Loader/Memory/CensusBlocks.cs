// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Formats.Memory;

namespace FiveStar.Loader.Memory;

/// <summary>
/// The census counts: per 4 GiB span of console addresses a table of <see cref="CensusFile.Counters"/> counts for each
/// of its 65,536 blocks, made at the span's first count (3 MiB each; the boot's game memory lies in about 20 spans).
/// Counting takes no lock and allocates nothing once the span exists.
/// </summary>
internal sealed class CensusBlocks
{
    /// <summary>Spans the table holds; counts in further spans are dropped (and counted).</summary>
    private const int MaxSpans = 64;

    private const int SpanShift = 32;
    private const int BlockShift = 16;
    private const ulong BlockMask = 0xFFFF;
    private const int BlocksPerSpan = 0x10000;

    /// <summary>A range past this many blocks is counted only at its first ones: no game view spans 4 GiB.</summary>
    private const ulong MaxRangeBlocks = 0x10000;

    private static readonly int Columns = CensusFile.Counters.Count;

    private readonly object _gate = new();
    private readonly ulong[] _keys = new ulong[MaxSpans];
    private readonly uint[]?[] _spans = new uint[MaxSpans][];
    private int _count;
    private long _dropped;

    /// <summary>Counts dropped because every span slot was taken.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Adds one to <paramref name="counter"/> of the block holding <paramref name="address"/>.</summary>
    [HotPath]
    public void Bump(ulong address, CensusCounter counter)
    {
        var span = Span(address >> SpanShift);

        if (span is null)
        {
            Interlocked.Increment(ref _dropped);

            return;
        }

        Interlocked.Increment(ref span[(((int)((address >> BlockShift) & BlockMask)) * Columns) + (int)counter]);
    }

    /// <summary>Adds one to <paramref name="counter"/> of every block [<paramref name="address"/>, + <paramref name="bytes"/>) touches.</summary>
    [HotPath]
    public void AddRange(ulong address, ulong bytes, CensusCounter counter)
    {
        if (bytes == 0)
        {
            Bump(address, counter);

            return;
        }

        ulong first = address >> BlockShift;
        ulong last = (address + bytes - 1) >> BlockShift;

        if (last - first >= MaxRangeBlocks)
        {
            last = first + MaxRangeBlocks - 1;
        }

        for (ulong block = first; block <= last; block++)
        {
            Bump(block << BlockShift, counter);
        }
    }

    /// <summary>Every block with a count, in address order, as (address, counts copied).</summary>
    public List<(ulong Address, uint[] Counts)> Snapshot()
    {
        var blocks = new List<(ulong, uint[])>();
        int spans = Volatile.Read(ref _count);
        var order = Enumerable.Range(0, spans).OrderBy(i => _keys[i]);

        foreach (int i in order)
        {
            var span = _spans[i]!;

            for (int block = 0; block < BlocksPerSpan; block++)
            {
                var counts = new ReadOnlySpan<uint>(span, block * Columns, Columns);

                if (counts.IndexOfAnyExcept(0u) >= 0)
                {
                    blocks.Add(((_keys[i] << SpanShift) | ((ulong)block << BlockShift), counts.ToArray()));
                }
            }
        }

        return blocks;
    }

    /// <summary>The span's table; made on first use.</summary>
    [HotPath]
    private uint[]? Span(ulong key)
    {
        int count = Volatile.Read(ref _count);

        for (int i = 0; i < count; i++)
        {
            if (_keys[i] == key)
            {
                return _spans[i];
            }
        }

        return Create(key);
    }

    private uint[]? Create(ulong key)
    {
        lock (_gate)
        {
            for (int i = 0; i < _count; i++)
            {
                if (_keys[i] == key)
                {
                    return _spans[i];
                }
            }

            if (_count == MaxSpans)
            {
                return null;
            }

            var span = new uint[BlocksPerSpan * Columns];
            _keys[_count] = key;
            _spans[_count] = span;
            Volatile.Write(ref _count, _count + 1);

            return span;
        }
    }
}
