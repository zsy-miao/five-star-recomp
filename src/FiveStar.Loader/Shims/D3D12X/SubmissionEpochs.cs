// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Submissions numbered in the order they begin, over every queue, with the fence value each has finished at: what a
/// submission reads of the loader's own (a ring descriptor a table record names, <see cref="Binding.DescriptorRing"/>)
/// carries its number, and may be reused once <see cref="Passed"/> has reached it, that is once this submission and
/// every one begun before it has passed its queue's fence.
/// </summary>
internal static class SubmissionEpochs
{
    /// <summary>Submissions begun and not yet known finished; more than the game has in flight (256 lists a call, a few calls a queue).</summary>
    private const int Capacity = 4096;

    private static readonly SubmissionEpoch[] Open = new SubmissionEpoch[Capacity];
    private static readonly object Gate = new();
    private static ulong _first = 1;
    private static int _head;
    private static int _count;
    private static ulong _passed;
    private static ulong _begun;
    private static long _unproven;
    private static long _present;

    /// <summary>Every submission up to this number has finished on the GPU.</summary>
    public static ulong Passed => Volatile.Read(ref _passed);

    /// <summary>The number of the submission begun last; 0 before the first.</summary>
    public static ulong Begun => Volatile.Read(ref _begun);

    /// <summary>Submissions dropped from the table unfinished because it was full: 0 unless a queue hangs.</summary>
    public static long Unproven => Interlocked.Read(ref _unproven);

    /// <summary>Presents so far, as the queues see them (set before each submission).</summary>
    public static long Present
    {
        get => Interlocked.Read(ref _present);
        set => Interlocked.Exchange(ref _present, value);
    }

    /// <summary>Every submission up to this number has finished, as the fences say now (a lock; <see cref="Passed"/> is as of the last submission).</summary>
    public static ulong PassedNow()
    {
        lock (Gate)
        {
            Advance();
        }

        return Volatile.Read(ref _passed);
    }

    /// <summary>A submission begins: its number.</summary>
    public static ulong Begin()
    {
        lock (Gate)
        {
            if (_count == Capacity)
            {
                Advance();
            }

            if (_count == Capacity)
            {
                Interlocked.Increment(ref _unproven);
                Pop();
            }

            Open[(_head + _count) % Capacity] = default;

            Volatile.Write(ref _begun, _first + (ulong)_count);

            return _first + (ulong)_count++;
        }
    }

    /// <summary>
    /// Submission <paramref name="epoch"/> was handed to its queue and has finished once <paramref name="fence"/> reaches
    /// <paramref name="value"/> (no fence: at once).
    /// </summary>
    public static void End(ulong epoch, nint fence, ulong value)
    {
        lock (Gate)
        {
            if (epoch >= _first && epoch - _first < (ulong)_count)
            {
                Open[(_head + (int)(epoch - _first)) % Capacity] = new SubmissionEpoch(fence, value);
            }

            Advance();
        }
    }

    /// <summary>Forgets every submission (tests).</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            (_first, _head, _count) = (1, 0, 0);
            Volatile.Write(ref _passed, 0);
            Volatile.Write(ref _begun, 0);
            Present = 0;
        }
    }

    /// <summary>Drops the oldest submissions that have finished.</summary>
    [HotPath]
    private static void Advance()
    {
        while (_count != 0 && Open[_head].Ended && SubmissionFences.Passed(Open[_head].Fence, Open[_head].Value))
        {
            Pop();
        }
    }

    [HotPath]
    private static void Pop()
    {
        Volatile.Write(ref _passed, _first++);
        _head = (_head + 1) % Capacity;
        _count--;
    }
}
