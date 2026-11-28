// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using FiveStar.Formats.Memory;
using FiveStar.Loader.Shims.D3D12X.Resources;

namespace FiveStar.Loader.Memory;

/// <summary>
/// The DirectStorage part of the memory census: what the workers spend reading, inflating and decoding, the game's
/// backlog, and how many stored pages repeat (a hash of their stored bytes), which is what a cache of decoded pages
/// would save. Cumulative values (<see cref="StorageMetric"/>); the census writes them with every file, so the file's
/// <c>S</c> lines give each 30 s window. Off (nothing counted, one test per request) unless the census is on.
/// </summary>
internal static unsafe class StorageCensus
{
    private static readonly long[] Values = new long[StorageMetrics.Count];
    private static readonly object HashGate = new();
    private static readonly HashSet<ulong> Hashes = [];

    /// <summary>Whether the census counts (<c>--memory-census</c>).</summary>
    public static bool Enabled { get; set; }

    /// <summary>A clock reading for <see cref="Since"/>; 0 when off.</summary>
    [HotPath]
    public static long Now()
    {
        if (!Enabled)
        {
            return 0;
        }

        return Stopwatch.GetTimestamp();
    }

    /// <summary>A request begins with <paramref name="backlog"/> entries submitted behind it.</summary>
    [HotPath]
    public static void Request(long backlog)
    {
        if (!Enabled)
        {
            return;
        }

        Interlocked.Increment(ref Values[(int)StorageMetric.Requests]);
        Interlocked.Add(ref Values[(int)StorageMetric.BacklogSum], backlog);
        long max = Volatile.Read(ref Values[(int)StorageMetric.BacklogMax]);

        if (backlog > max)
        {
            Interlocked.CompareExchange(ref Values[(int)StorageMetric.BacklogMax], backlog, max);
        }
    }

    /// <summary>Adds the ticks since <paramref name="start"/> (a <see cref="Now"/>) to <paramref name="metric"/>.</summary>
    [HotPath]
    public static void Since(long start, StorageMetric metric)
    {
        if (start != 0)
        {
            Interlocked.Add(ref Values[(int)metric], Stopwatch.GetTimestamp() - start);
        }
    }

    /// <summary>A zlib request inflated <paramref name="stored"/> into <paramref name="inflated"/> bytes since <paramref name="start"/>.</summary>
    [HotPath]
    public static void Inflated(long start, ReadOnlySpan<byte> stored, long inflated)
    {
        if (start == 0)
        {
            return;
        }

        Since(start, StorageMetric.ZlibTicks);
        Interlocked.Increment(ref Values[(int)StorageMetric.ZlibPages]);
        Interlocked.Add(ref Values[(int)StorageMetric.ZlibInBytes], stored.Length);
        Interlocked.Add(ref Values[(int)StorageMetric.ZlibOutBytes], inflated);

        if (Repeats(stored))
        {
            Interlocked.Increment(ref Values[(int)StorageMetric.ZlibRepeats]);
            Interlocked.Add(ref Values[(int)StorageMetric.ZlibRepeatBytes], inflated);
        }
    }

    /// <summary>A BCPack page of <paramref name="codec"/> was decoded from <paramref name="stored"/> into <paramref name="decoded"/> bytes since <paramref name="start"/>.</summary>
    [HotPath]
    public static void Decoded(long start, int codec, ReadOnlySpan<byte> stored, long decoded)
    {
        if (start == 0 || codec < 1 || codec > StorageMetrics.Codecs)
        {
            return;
        }

        Interlocked.Add(ref Values[StorageMetrics.Codec(codec, StorageMetrics.Ticks)], Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref Values[StorageMetrics.Codec(codec, StorageMetrics.Pages)]);
        Interlocked.Add(ref Values[StorageMetrics.Codec(codec, StorageMetrics.InBytes)], stored.Length);
        Interlocked.Add(ref Values[StorageMetrics.Codec(codec, StorageMetrics.OutBytes)], decoded);

        if (Repeats(stored))
        {
            Interlocked.Increment(ref Values[(int)StorageMetric.BcPackRepeats]);
            Interlocked.Add(ref Values[(int)StorageMetric.BcPackRepeatBytes], decoded);
        }
    }

    /// <summary>The values so far.</summary>
    public static long[] Snapshot()
    {
        var values = new long[Values.Length];

        for (int i = 0; i < values.Length; i++)
        {
            values[i] = Interlocked.Read(ref Values[i]);
        }

        return values;
    }

    /// <summary>Whether bytes with this hash were stored before; notes the hash otherwise.</summary>
    private static bool Repeats(ReadOnlySpan<byte> stored)
    {
        ulong hash;

        fixed (byte* bytes = stored)
        {
            hash = ContentHash.Of(bytes, (ulong)stored.Length);
        }

        lock (HashGate)
        {
            if (Hashes.Add(hash))
            {
                Values[(int)StorageMetric.DistinctPages] = Hashes.Count;

                return false;
            }

            return true;
        }
    }
}
