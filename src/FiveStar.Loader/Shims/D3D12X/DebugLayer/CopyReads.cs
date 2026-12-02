// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// With the debug layer on (<see cref="QueueHazards.Enabled"/>): whether a CopyBufferRegion into title memory is
/// followed by a barrier before the list's next read of it. The debug layer reports the desktop buffer over title
/// memory in states it never left (#538), as the shim orders that memory with the game's own barriers; this counts the
/// case those messages could hide, a copy then work in the same list with no barrier between. Per list: the copies
/// since its last barrier; at each draw, dispatch or ExecuteIndirect after one, whether its index buffer or indirect
/// arguments overlap a copied range (a read known to race the copy) or not (shader reads, whose ranges are unknown);
/// at Close, copies no barrier followed. Diagnostic only: nothing is changed.
/// </summary>
internal static class CopyReads
{
    private const int KeptRanges = 32;
    private const int Examples = 12;

    private static readonly ConcurrentDictionary<nint, ListCopies> Lists = new();
    private static long _copies;
    private static long _barriered;
    private static long _workAfter;
    private static long _overlapping;
    private static long _openAtClose;
    private static long _logged;

    public static bool Enabled => QueueHazards.Enabled;

    /// <summary>"N copies into title memory, ..." for the log.</summary>
    public static string Summary => string.Create(CultureInfo.InvariantCulture, $"[copy reads] {Interlocked.Read(ref _copies)} copies into title memory: {Interlocked.Read(ref _barriered)} followed by a barrier first, {Interlocked.Read(ref _workAfter)} work after one with no barrier between ({Interlocked.Read(ref _overlapping)} of them reading a copied range as index or indirect data), {Interlocked.Read(ref _openAtClose)} lists closed with copies no barrier followed");

    /// <summary>A copy of <paramref name="bytes"/> into title memory at <paramref name="address"/> recorded on <paramref name="list"/>.</summary>
    public static void Copied(nint list, ulong address, ulong bytes)
    {
        if (address == 0 || bytes == 0)
        {
            return;
        }

        Interlocked.Increment(ref _copies);
        var copies = Lists.GetOrAdd(list, static _ => new ListCopies());

        lock (copies)
        {
            if (copies.Ranges.Count < KeptRanges)
            {
                copies.Ranges.Add((address, bytes));
            }

            copies.Pending++;
        }
    }

    /// <summary>A barrier recorded on <paramref name="list"/>: the copies before it are ordered.</summary>
    public static void Barrier(nint list)
    {
        if (!Lists.TryGetValue(list, out var copies))
        {
            return;
        }

        lock (copies)
        {
            Interlocked.Add(ref _barriered, copies.Pending);
            copies.Clear();
        }
    }

    /// <summary>The list's index buffer now reads <paramref name="bytes"/> at <paramref name="address"/> (0 for none).</summary>
    public static void Index(nint list, ulong address, ulong bytes)
    {
        var copies = Lists.GetOrAdd(list, static _ => new ListCopies());

        lock (copies)
        {
            copies.Index = (address, bytes);
        }
    }

    /// <summary>
    /// A draw, dispatch or ExecuteIndirect recorded on <paramref name="list"/>, with the indirect arguments it reads
    /// (<paramref name="arguments"/>, 0 for none); <paramref name="indexed"/> when it reads the index buffer.
    /// </summary>
    public static void Work(nint list, bool indexed, ulong arguments, ulong argumentBytes, string what)
    {
        if (!Lists.TryGetValue(list, out var copies))
        {
            return;
        }

        lock (copies)
        {
            if (copies.Pending == 0)
            {
                return;
            }

            bool overlaps = (indexed && copies.Overlaps(copies.Index.Address, copies.Index.Bytes)) || copies.Overlaps(arguments, argumentBytes);
            Interlocked.Add(ref _workAfter, copies.Pending);

            if (overlaps)
            {
                Interlocked.Add(ref _overlapping, copies.Pending);
            }

            if (Interlocked.Increment(ref _logged) <= Examples)
            {
                var (address, bytes) = copies.Ranges[0];
                ShimContext.Log?.Info(string.Create(CultureInfo.InvariantCulture, $"  [copy reads] {what} after {copies.Pending} copies into title memory (the first 0x{bytes:x} bytes at 0x{address:x}) with no barrier between; reads a copied range as index or indirect data: {overlaps}"));
            }

            copies.Clear();
        }
    }

    /// <summary>The list closed: copies no barrier followed reach the next lists unordered.</summary>
    public static void Closed(nint list)
    {
        if (!Lists.TryGetValue(list, out var copies))
        {
            return;
        }

        lock (copies)
        {
            if (copies.Pending != 0)
            {
                Interlocked.Increment(ref _openAtClose);
            }

            copies.Clear();
            copies.Index = (0, 0);
        }
    }

    private sealed class ListCopies
    {
        public List<(ulong Address, ulong Bytes)> Ranges { get; } = [];

        public long Pending { get; set; }

        public (ulong Address, ulong Bytes) Index { get; set; }

        public bool Overlaps(ulong address, ulong bytes)
        {
            if (address == 0 || bytes == 0)
            {
                return false;
            }

            foreach (var (start, length) in Ranges)
            {
                if (address < start + length && start < address + bytes)
                {
                    return true;
                }
            }

            return false;
        }

        public void Clear()
        {
            Ranges.Clear();
            Pending = 0;
        }
    }
}
