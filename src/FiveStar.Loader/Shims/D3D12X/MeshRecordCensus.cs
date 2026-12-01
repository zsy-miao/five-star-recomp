// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// <c>--mesh-record-census</c>: the second and third counts of the mesh records ExecuteIndirects run, by pipeline and by
/// how the call ran (<see cref="IndirectPath"/>). The console's mesh dispatch reads the first count only and the title
/// leaves the other two as its memory held them, while the desktop multiplies all three: a record (x, 0, 0) draws
/// nothing there and (x, 2, 1) draws twice. The records are read from title memory on the CPU when the call is
/// recorded, so a record the GPU writes shows what an earlier frame's pass left there: enough to tell whether its
/// writer fills the two counts at all. They are read through the kernel (ReadProcessMemory on this process), which
/// reports unreadable memory instead of faulting and costs microseconds; asking VirtualQuery first took milliseconds
/// a call inside the game's large allocations, some thousands of times a frame on its recording threads.
/// </summary>
internal static unsafe class MeshRecordCensus
{
    /// <summary>The records read of one call, and the rows the sample line names.</summary>
    private const uint MaxRecords = 64;
    private const int RowsShown = 12;
    private const uint RecordBytes = 12;
    private const uint MaxStride = 32;

    private static readonly ConcurrentDictionary<(nint Pipeline, IndirectPath Path), MeshRecordTally> Tallies = new();
    private static long _unread;

    /// <summary>Whether mesh ExecuteIndirects are counted.</summary>
    public static bool Enabled { get; set; }

    /// <summary>"; mesh record census: ..." for the sample line: the totals and the rows with a count other than 1; empty when off.</summary>
    public static string Summary
    {
        get
        {
            if (!Enabled)
            {
                return string.Empty;
            }

            var rows = Tallies.ToArray();
            var odd = rows.Where(row => row.Value.Zero + row.Value.Above > 0).OrderByDescending(row => row.Value.Zero + row.Value.Above).Take(RowsShown).Select(Describe);
            var paths = rows.GroupBy(row => row.Key.Path).OrderBy(path => path.Key)
                .Select(path => string.Create(CultureInfo.InvariantCulture, $"{path.Key} {path.Sum(row => row.Value.Calls)}/{path.Sum(row => row.Value.Zero)}/{path.Sum(row => row.Value.Above)}"));

            return string.Create(
                CultureInfo.InvariantCulture,
                $"; mesh record census: {rows.Sum(row => row.Value.Calls)} mesh draws, {Interlocked.Read(ref _unread)} more not read; records (x, 1, 1) {rows.Sum(row => row.Value.Plain)}, x = 0 {rows.Sum(row => row.Value.Empty)}, a second or third count of 0 {rows.Sum(row => row.Value.Zero)}, one above 1 {rows.Sum(row => row.Value.Above)}; by path (draws/records with a 0/with one above 1) {string.Join(", ", paths)}: {string.Join("; ", odd)}");
        }
    }

    /// <summary>One line per pipeline and path, the most records first; none when off.</summary>
    public static IEnumerable<string> Lines()
    {
        if (!Enabled)
        {
            return [];
        }

        return Tallies.ToArray().OrderByDescending(row => row.Value.Records).Select(Describe).ToList();
    }

    /// <summary>
    /// A mesh ExecuteIndirect of <paramref name="pipeline"/> ran by <paramref name="path"/>: up to
    /// <paramref name="maxCount"/> records of <paramref name="stride"/> bytes where the CPU reads them, at
    /// <paramref name="at"/>, bounded by the count at <paramref name="countAt"/> when there is one.
    /// </summary>
    public static void Note(IndirectPath path, nint pipeline, nint at, uint stride, uint maxCount, nint countAt)
    {
        uint records = Math.Min(maxCount, MaxRecords);
        byte* copy = stackalloc byte[(int)(MaxRecords * MaxStride)];

        if (at == 0 || stride < RecordBytes || stride > MaxStride || records == 0 || !TryRead(at, copy, stride * records))
        {
            Interlocked.Increment(ref _unread);

            return;
        }

        uint count = 0;

        if (countAt != 0 && TryRead(countAt, &count, sizeof(uint)))
        {
            records = Math.Min(records, count);
        }

        var tally = Tallies.GetOrAdd((pipeline, path), static _ => new MeshRecordTally());
        Interlocked.Increment(ref tally.Calls);

        for (uint record = 0; record < records; record++)
        {
            uint* counts = (uint*)(copy + (record * stride));
            tally.Add(counts[0], counts[1], counts[RecordBytes / sizeof(uint) - 1]);
        }
    }

    /// <summary>Copies <paramref name="bytes"/> at <paramref name="address"/> through the kernel; false when they cannot be read.</summary>
    public static bool TryRead(nint address, void* copy, uint bytes)
    {
        nuint done = 0;

        return Kernel32.ReadProcessMemory(Kernel32.GetCurrentProcess(), address, copy, bytes, &done) != 0 && done == bytes;
    }

    /// <summary>The game's own DispatchMesh(<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>) with <paramref name="pipeline"/> (<see cref="IndirectPath.Called"/>).</summary>
    public static void NoteCall(nint pipeline, uint x, uint y, uint z)
    {
        var tally = Tallies.GetOrAdd((pipeline, IndirectPath.Called), static _ => new MeshRecordTally());
        Interlocked.Increment(ref tally.Calls);
        tally.Add(x, y, z);
    }

    /// <summary>Forgets every count (tests).</summary>
    public static void Reset()
    {
        Tallies.Clear();
        Interlocked.Exchange(ref _unread, 0);
    }

    private static string Describe(KeyValuePair<(nint Pipeline, IndirectPath Path), MeshRecordTally> row)
    {
        return $"{QueueProgress.PipelineName(row.Key.Pipeline)} {row.Key.Path}: {row.Value.Describe()}";
    }
}
