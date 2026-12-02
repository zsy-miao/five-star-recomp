// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Numerics;

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// With <c>--table-census</c>: what a bind's compare could skip with write tracking of the view heap's memory. Per
/// present, the 4 KiB and 64 KiB pages holding records a bind found changed (the game wrote them into the heap's memory
/// itself: the pages a write guard would fault on once a present), and the binds and records with no change at all.
/// </summary>
internal static class BindPages
{
    private const int SmallShift = 12;
    private const int LargeShift = 16;
    private const int BitsPerWord = 64;

    private static ulong[] _small = new ulong[1];
    private static ulong[] _large = new ulong[1];
    private static long _present = -1;
    private static long _frames;
    private static long _smallPages;
    private static long _largePages;
    private static long _binds;
    private static long _quietBinds;
    private static long _records;
    private static long _quietRecords;

    public static bool Enabled => TableRewrites.Enabled;

    /// <summary>"... per present" for the table-bind summary; empty when off.</summary>
    public static string Summary
    {
        get
        {
            long frames = Math.Max(1, Interlocked.Read(ref _frames));

            if (!Enabled)
            {
                return string.Empty;
            }

            return string.Create(CultureInfo.InvariantCulture, $"; heap pages with records the game wrote, per present: {(double)Interlocked.Read(ref _smallPages) / frames:F0} of 4 KiB, {(double)Interlocked.Read(ref _largePages) / frames:F0} of 64 KiB over {frames} presents; binds with no record changed {Interlocked.Read(ref _quietBinds)} of {Interlocked.Read(ref _binds)}, holding {Interlocked.Read(ref _quietRecords)} of {Interlocked.Read(ref _records)} compared records");
        }
    }

    /// <summary>The heap's memory spans <paramref name="bytes"/>: the page maps are made for it.</summary>
    public static void Size(ulong bytes)
    {
        if (Enabled && (ulong)_small.Length * BitsPerWord << SmallShift < bytes)
        {
            _small = new ulong[(bytes >> SmallShift) / BitsPerWord + 1];
            _large = new ulong[(bytes >> LargeShift) / BitsPerWord + 1];
        }
    }

    /// <summary>A bind found the record at <paramref name="offset"/> bytes into the heap changed.</summary>
    public static void Changed(ulong offset)
    {
        Mark(_small, offset >> SmallShift);
        Mark(_large, offset >> LargeShift);
    }

    /// <summary>A bind compared <paramref name="records"/> records and found <paramref name="changed"/> changed; counts the pages of the present before when it is new.</summary>
    public static void Bind(uint records, uint changed)
    {
        Interlocked.Increment(ref _binds);
        Interlocked.Add(ref _records, records);

        if (changed == 0)
        {
            Interlocked.Increment(ref _quietBinds);
            Interlocked.Add(ref _quietRecords, records);
        }

        long present = SubmissionEpochs.Present;
        long seen = Volatile.Read(ref _present);

        if (present != seen && Interlocked.CompareExchange(ref _present, present, seen) == seen)
        {
            Interlocked.Increment(ref _frames);
            Interlocked.Add(ref _smallPages, CountAndClear(_small));
            Interlocked.Add(ref _largePages, CountAndClear(_large));
        }
    }

    private static void Mark(ulong[] map, ulong page)
    {
        ulong word = page / BitsPerWord;

        if (word < (ulong)map.Length)
        {
            Interlocked.Or(ref map[word], 1UL << (int)(page % BitsPerWord));
        }
    }

    private static long CountAndClear(ulong[] map)
    {
        long count = 0;

        for (int i = 0; i < map.Length; i++)
        {
            count += BitOperations.PopCount(Interlocked.Exchange(ref map[i], 0));
        }

        return count;
    }
}
