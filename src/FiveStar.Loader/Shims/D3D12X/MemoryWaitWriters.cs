// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The lists that recorded the last bottom-of-pipe writes to each address (<see cref="WriterHistory"/>), for
/// <see cref="MemoryWaits"/>: whether a write that meets a wait was submitted after it was recorded (it is then on a
/// queue and lands without anything else the CPU does), to which queue, and whether that queue has run it.
/// </summary>
internal static unsafe class MemoryWaitWriters
{
    /// <summary>ID3D12Fence::GetCompletedValue (d3d12.h).</summary>
    private const int GetCompletedValueSlot = 8;

    private static readonly ConcurrentDictionary<ulong, WriterHistory> Writers = new();

    /// <summary>A bottom-of-pipe write of <paramref name="bytes"/> (4 or 8) of <paramref name="value"/> to <paramref name="address"/> recorded in <paramref name="list"/>.</summary>
    [HotPath]
    public static void Wrote(XboxObject* list, ulong address, ulong value, int bytes)
    {
        var waits = ListMemoryWaits.Of(list);
        waits->Wrote(address);
        History(address).Add((nint)list, Stopwatch.GetTimestamp(), value, bytes, waits->Recording, ListSegments.Of(list)->Count);
    }

    private static WriterHistory History(ulong address)
    {
        return Writers.GetOrAdd(address, static _ => new WriterHistory());
    }

    /// <summary>The value <paramref name="list"/> wrote to <paramref name="address"/> when it is still the last list that recorded a write there.</summary>
    public static bool LastWrite(nint list, ulong address, out ulong value, out int bytes)
    {
        value = 0;
        bytes = 0;

        if (!Writers.TryGetValue(address, out var history) || !history.Last(out var writer) || writer.List != list)
        {
            return false;
        }

        value = writer.Value;
        bytes = writer.Bytes;

        return true;
    }

    /// <summary>The value <paramref name="list"/> wrote to <paramref name="address"/> last, whoever wrote there since; false when the cell's history no longer holds it.</summary>
    public static bool OwnWrite(nint list, ulong address, out ulong value, out int bytes)
    {
        value = 0;
        bytes = 0;

        if (!Writers.TryGetValue(address, out var history))
        {
            return false;
        }

        bool found = false;

        foreach (var entry in history.Entries())
        {
            if (entry.List == list)
            {
                value = entry.Value;
                bytes = entry.Bytes;
                found = true;
            }
        }

        return found;
    }

    /// <summary>
    /// Whether a write to <paramref name="address"/> that meets the wait (<paramref name="comparison"/>,
    /// <paramref name="value"/>, <paramref name="mask"/>) has been submitted: its list was submitted with the write in
    /// its recording. <paramref name="writer"/> is that write (the newest such).
    /// </summary>
    public static bool Submitted(ulong address, int comparison, ulong value, ulong mask, out WriterEntry writer)
    {
        writer = default;

        if (!Writers.TryGetValue(address, out var history))
        {
            return false;
        }

        foreach (var entry in history.Entries())
        {
            if (entry.Submitted && MemoryComparison.Holds(comparison, entry.Value, value, mask))
            {
                writer = entry;
            }
        }

        return writer.List != 0;
    }

    /// <summary>
    /// The first submitted write to <paramref name="address"/> of a value that meets the wait: once the fence of
    /// <paramref name="run"/> reaches its value, the write has landed. False when no such write is submitted yet.
    /// </summary>
    public static bool Ran(ulong address, int comparison, ulong value, ulong mask, out WriterEntry run)
    {
        run = default;

        if (!Writers.TryGetValue(address, out var history))
        {
            return false;
        }

        foreach (var entry in history.Entries())
        {
            if (entry.Fence != 0 && MemoryComparison.Holds(comparison, entry.Value, value, mask))
            {
                run = entry;

                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <paramref name="list"/> (a wrapper) ran as the submission that ends at <paramref name="value"/> of the queue's
    /// shim <paramref name="fence"/>: its writes are stamped with it, unless the list holds waits. Such a list's writes
    /// take the fence of their segment (<see cref="Ran(nint, int, in WriterEntry)"/>) or none: the end of its
    /// submission stands behind its own later waits, and a reader made to wait for that end, whose write one of
    /// those waits needs, held its queue until the watcher's timeout (on a queue's first submission no segment fence
    /// exists yet, and the whole submission's fence was stamped instead).
    /// </summary>
    [HotPath]
    public static void Ran(nint list, nint fence, ulong value)
    {
        if (MemoryWaits.HasWaits(list))
        {
            return;
        }

        var run = new WriterEntry { Fence = fence, FenceValue = value, QueueFence = fence, QueueValue = value };
        Ran(list, -1, run);
    }

    /// <summary>
    /// Segment <paramref name="segment"/> of <paramref name="list"/> (a wrapper) was given to its queue, followed by
    /// the Signal of <paramref name="run"/>'s fence: the writes recorded in that segment are stamped with it.
    /// </summary>
    [HotPath]
    public static void Ran(nint list, int segment, in WriterEntry run)
    {
        var waits = ListMemoryWaits.Of((XboxObject*)list);
        int written = waits->Writes;

        if (written > ListMemoryWaits.WriteCapacity)
        {
            written = ListMemoryWaits.WriteCapacity;
        }

        for (int i = 0; i < written; i++)
        {
            if (Writers.TryGetValue(waits->Written[i], out var history))
            {
                history.Ran(list, waits->Recording, segment, run);
            }
        }
    }

    /// <summary><paramref name="list"/> (a wrapper) is being submitted to <paramref name="queue"/>: the writes of its recording are marked as on their way.</summary>
    [HotPath]
    public static void Submitted(nint list, XboxQueueObject* queue)
    {
        var waits = ListMemoryWaits.Of((XboxObject*)list);
        waits->SubmittedAt = Stopwatch.GetTimestamp();
        waits->Queue = queue->Number;
        waits->Thread = Environment.CurrentManagedThreadId;

        MarkSubmitted(list, queue->Number);
        MemoryWaits.Submitting();
        MemoryWaits.WriterSubmitted(list, queue->Number);
    }

    /// <summary>The writes of <paramref name="list"/>'s recording are submitted to queue <paramref name="queue"/> by the calling thread.</summary>
    [HotPath]
    internal static void MarkSubmitted(nint list, int queue)
    {
        var waits = ListMemoryWaits.Of((XboxObject*)list);
        int written = waits->Writes;

        if (written > ListMemoryWaits.WriteCapacity)
        {
            written = ListMemoryWaits.WriteCapacity;
        }

        for (int i = 0; i < written; i++)
        {
            if (Writers.TryGetValue(waits->Written[i], out var history))
            {
                history.Submitted(list, waits->Recording, queue, Environment.CurrentManagedThreadId);
            }
        }
    }

    /// <summary>Who writes <paramref name="address"/>, as far as the lists show: the remembered writes, oldest first.</summary>
    public static string Describe(ulong address)
    {
        if (!Writers.TryGetValue(address, out var history))
        {
            return "no list recorded a write there";
        }

        var text = new StringBuilder();

        foreach (var entry in history.Entries())
        {
            if (text.Length != 0)
            {
                text.Append("; ");
            }

            text.Append(Describe(entry));
        }

        return text.ToString();
    }

    private static string Describe(in WriterEntry writer)
    {
        string recorded = $"list 0x{writer.List:x} recorded 0x{writer.Value:x} there {Milliseconds(writer.At)} ms ago";

        if (writer.Fence != 0)
        {
            return $"{recorded}, submitted to queue #{writer.Queue} to end at {writer.FenceValue} of fence 0x{writer.Fence:x} (now at {Completed(writer.Fence)})";
        }

        if (writer.Submitted)
        {
            return $"{recorded} and is being submitted to queue #{writer.Queue}";
        }

        return $"{recorded} and has not been submitted since";
    }

    private static ulong Completed(nint fence)
    {
        return ((delegate* unmanaged<nint, ulong>)ComObject.Slot(fence, GetCompletedValueSlot))(fence);
    }

    private static long Milliseconds(long since)
    {
        return (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;
    }
}
