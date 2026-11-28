// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// With <c>--texture-convert-once</c>, a CPU-mapped texture outside XMem pages (a glyph cache, small tables in memory the
/// game commits itself) is read at the frame check only when write watch says a page of it was written since the last
/// check: the game's commits are made with MEM_WRITE_WATCH then, and a GPU upload heap with the heap's write-watch flag.
/// Textures sharing a page are asked together, in one read-and-reset of their pages, so no write is taken by a neighbour's
/// reset. Memory write watch cannot answer for is read every frame, as before; so is everything while the memory census
/// runs, whose scans take the same marks.
/// </summary>
internal static unsafe class WatchedWrites
{
    /// <summary>winbase.h WRITE_WATCH_FLAG_RESET.</summary>
    private const uint Reset = 1;

    /// <summary>Written pages asked for per call.</summary>
    private const int Batch = 4096;

    private const ulong PageMask = 0xFFF;

    private static readonly nint[] Pages = new nint[Batch];

    /// <summary>The textures of <paramref name="textures"/> written since the last check (all of them when write watch cannot tell); on one thread at a time.</summary>
    public static List<GpuTexture> Written(List<GpuTexture> textures)
    {
        if (Memory.MemoryCensus.Active is not null || textures.Count == 0)
        {
            return textures;
        }

        var written = new List<GpuTexture>();
        var sorted = textures.OrderBy(t => t.Address).ToList();
        int first = 0;

        while (first < sorted.Count)
        {
            // A group: textures whose page spans overlap, asked in one call over their union.
            ulong start = sorted[first].Address & ~PageMask;
            ulong end = PageEnd(sorted[first]);
            int last = first;

            while (last + 1 < sorted.Count && (sorted[last + 1].Address & ~PageMask) < end)
            {
                last++;
                end = Math.Max(end, PageEnd(sorted[last]));
            }

            var group = sorted.GetRange(first, last - first + 1);
            written.AddRange(WrittenIn(group, start, end));
            first = last + 1;
        }

        return written;
    }

    private static ulong PageEnd(GpuTexture texture)
    {
        return (texture.Address + texture.Size + PageMask) & ~PageMask;
    }

    /// <summary>The textures of <paramref name="group"/> a written page of [<paramref name="start"/>, <paramref name="end"/>) lies in; all when write watch cannot tell.</summary>
    private static List<GpuTexture> WrittenIn(List<GpuTexture> group, ulong start, ulong end)
    {
        var pages = new List<ulong>();

        for (ulong at = start; at < end;)
        {
            nuint count = Batch;
            uint granularity = 0;

            fixed (nint* buffer = Pages)
            {
                if (Kernel32.GetWriteWatch(Reset, (nint)at, (nuint)(end - at), buffer, &count, &granularity) != 0)
                {
                    return group;
                }
            }

            for (nuint i = 0; i < count; i++)
            {
                pages.Add((ulong)Pages[i]);
            }

            if (count < Batch)
            {
                break;
            }

            at = (ulong)Pages[Batch - 1] + granularity;
        }

        return group.Where(t => pages.Any(p => p < t.Address + t.Size && p + PageMask + 1 > t.Address)).ToList();
    }
}
