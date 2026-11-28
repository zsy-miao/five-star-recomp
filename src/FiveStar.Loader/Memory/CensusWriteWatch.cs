// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Formats.Memory;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Memory;

/// <summary>
/// The CPU's writes to memory the game committed itself: with the census on, those allocations are made with
/// MEM_WRITE_WATCH, and each scan asks the kernel which of their 4 KiB pages were written since the last (and resets).
/// The GPU's writes into the same memory do not count: write watch follows the CPU's page tables only. Section views
/// (XMem pages) cannot be write-watched; <see cref="CensusGuards"/> samples those.
/// </summary>
internal sealed unsafe class CensusWriteWatch
{
    /// <summary>winbase.h WRITE_WATCH_FLAG_RESET.</summary>
    private const uint Reset = 1;

    /// <summary>Addresses asked for per call: 8 MiB of buffer, 2 GiB of 4 KiB pages.</summary>
    private const int Batch = 1 << 20;

    private readonly object _gate = new();
    private readonly List<(nint Start, ulong Size)> _ranges = [];
    private nint[]? _buffer;
    private long _failures;

    /// <summary>Scans whose GetWriteWatch failed (a range freed by the game, for one).</summary>
    public long Failures => Interlocked.Read(ref _failures);

    /// <summary>Bytes watched.</summary>
    public ulong Bytes { get; private set; }

    /// <summary>A range made with MEM_WRITE_WATCH.</summary>
    public void Add(nint start, ulong size)
    {
        lock (_gate)
        {
            _ranges.Add((start, size));
            Bytes += size;
        }
    }

    /// <summary>Counts each written block once (<see cref="CensusCounter.CpuWrite"/>) and every watched block (<see cref="CensusCounter.Watched"/>).</summary>
    public void Scan(CensusBlocks blocks)
    {
        lock (_gate)
        {
            _buffer ??= new nint[Batch];

            foreach (var (start, size) in _ranges)
            {
                blocks.AddRange((ulong)start, size, CensusCounter.Watched);
                ScanRange(blocks, start, size);
            }
        }
    }

    private void ScanRange(CensusBlocks blocks, nint start, ulong size)
    {
        ulong end = (ulong)start + size;
        ulong at = (ulong)start;
        ulong lastBlock = ulong.MaxValue;

        while (at < end)
        {
            nuint count = (nuint)Batch;
            uint granularity = 0;

            fixed (nint* addresses = _buffer)
            {
                if (Kernel32.GetWriteWatch(Reset, (nint)at, (nuint)(end - at), addresses, &count, &granularity) != 0)
                {
                    Interlocked.Increment(ref _failures);

                    return;
                }
            }

            for (nuint i = 0; i < count; i++)
            {
                ulong block = (ulong)_buffer![i] / CensusBlock.Bytes;

                if (block != lastBlock)
                {
                    blocks.Bump(block * CensusBlock.Bytes, CensusCounter.CpuWrite);
                    lastBlock = block;
                }
            }

            if (count < (nuint)Batch)
            {
                return;
            }

            at = (ulong)_buffer![(int)count - 1] + granularity;
        }
    }
}
