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
        History(address).Add((nint)list, Stopwatch.GetTimestamp(), value, bytes, waits->SubmittedAt);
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

    /// <summary>
    /// Whether a write to <paramref name="address"/> that meets the wait (<paramref name="comparison"/>,
    /// <paramref name="value"/>, <paramref name="mask"/>) has been submitted: its list was submitted after it recorded
    /// the write. <paramref name="writer"/> is that list (the newest such), 0 when there is none.
    /// </summary>
    public static bool Submitted(ulong address, int comparison, ulong value, ulong mask, out nint writer)
    {
        writer = 0;

        if (!Writers.TryGetValue(address, out var history))
        {
            return false;
        }

        foreach (var entry in history.Entries())
        {
            if (MemoryComparison.Holds(comparison, entry.Value, value, mask) && WasSubmitted(entry))
            {
                writer = entry.List;
            }
        }

        return writer != 0;
    }

    private static bool WasSubmitted(in WriterEntry entry)
    {
        return entry.Submitted || ListMemoryWaits.Of((XboxObject*)entry.List)->SubmittedAt >= entry.At;
    }

    /// <summary><paramref name="list"/> (a wrapper) is being submitted to <paramref name="queue"/>.</summary>
    [HotPath]
    public static void Submitted(nint list, XboxQueueObject* queue)
    {
        var waits = ListMemoryWaits.Of((XboxObject*)list);
        waits->SubmittedAt = Stopwatch.GetTimestamp();
        waits->Queue = queue->Number;
        waits->Thread = Environment.CurrentManagedThreadId;
        MemoryWaits.Submitting();
        MemoryWaits.WriterSubmitted(list, queue->Number);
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
        var waits = ListMemoryWaits.Of((XboxObject*)writer.List);
        string recorded = $"list 0x{writer.List:x} recorded 0x{writer.Value:x} there {Milliseconds(writer.At)} ms ago";

        if (writer.Submitted)
        {
            return $"{recorded} and was submitted (recorded again since)";
        }

        if (waits->SubmittedAt < writer.At)
        {
            return $"{recorded} and has not been submitted since";
        }

        var submission = ListSubmission.Of(writer.List);
        ulong completed = 0;

        if (submission->Fence != 0)
        {
            completed = ((delegate* unmanaged<nint, ulong>)ComObject.Slot(submission->Fence, GetCompletedValueSlot))(submission->Fence);
        }

        return $"{recorded}, submitted to queue #{waits->Queue} {Milliseconds(waits->SubmittedAt)} ms ago (fence {completed} of {submission->Value})";
    }

    private static long Milliseconds(long since)
    {
        return (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;
    }
}
