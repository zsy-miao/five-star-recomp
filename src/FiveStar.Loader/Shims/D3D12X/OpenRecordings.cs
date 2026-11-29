// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The recordings that are open or closed but not yet submitted, each with the submission number
/// (<see cref="SubmissionEpochs.Begun"/>) at which its list was reset. A recording made before a descriptor record was
/// written over may hold a copy of it in a table, and reads it only when it is submitted; until then nothing marks
/// the descriptor as read. <see cref="Oldest"/> tells the <see cref="Binding.DescriptorRing"/> whether such a
/// recording is still out. A list is known here by its address only, never read through it; one not submitted
/// within <see cref="MaxAge"/> submissions (abandoned, or its list freed) is dropped and counted.
/// </summary>
internal static class OpenRecordings
{
    /// <summary>Submissions after which a recording never submitted no longer holds descriptors back.</summary>
    public const ulong MaxAge = 4096;

    private static readonly Dictionary<nint, ulong> Opened = [];
    private static readonly object Gate = new();
    private static ulong _oldest = ulong.MaxValue;
    private static ulong _oldestAt = ulong.MaxValue;
    private static long _abandoned;

    /// <summary>Recordings dropped unsubmitted after <see cref="MaxAge"/> submissions.</summary>
    public static long Abandoned => Interlocked.Read(ref _abandoned);

    /// <summary><paramref name="list"/> starts a new recording (its Reset).</summary>
    public static void Reset(nint list)
    {
        lock (Gate)
        {
            Opened[list] = SubmissionEpochs.Begun;
        }
    }

    /// <summary>The recording of <paramref name="list"/> is submitted: what it reads is marked from here on.</summary>
    public static void Submitted(nint list)
    {
        lock (Gate)
        {
            if (Opened.Remove(list, out ulong opened) && opened <= _oldest)
            {
                _oldestAt = ulong.MaxValue;
            }
        }
    }

    /// <summary>
    /// The submission number at which the oldest recording still out was opened; the largest value when none is. Worked
    /// out once a submission number: recordings opened since are newer, and those submitted since only make it later.
    /// </summary>
    public static ulong Oldest()
    {
        ulong begun = SubmissionEpochs.Begun;

        if (Volatile.Read(ref _oldestAt) == begun)
        {
            return Volatile.Read(ref _oldest);
        }

        lock (Gate)
        {
            if (_oldestAt != begun)
            {
                _oldest = Scan(begun);
                _oldestAt = begun;
            }

            return _oldest;
        }
    }

    /// <summary>Forgets every recording (tests).</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Opened.Clear();
            _oldestAt = ulong.MaxValue;
        }
    }

    private static ulong Scan(ulong begun)
    {
        ulong oldest = ulong.MaxValue;

        foreach (var (list, opened) in Opened)
        {
            if (begun - opened > MaxAge)
            {
                Opened.Remove(list);
                Interlocked.Increment(ref _abandoned);
            }
            else if (opened < oldest)
            {
                oldest = opened;
            }
        }

        return oldest;
    }
}
