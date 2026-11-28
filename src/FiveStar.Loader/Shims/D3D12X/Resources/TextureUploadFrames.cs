// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// How texture uploads spread over frames: the upload time (detile, record, submit; summed over the threads that ran
/// it) and bytes of each frame, counted into buckets when the frame ends, with the worst frame. A burst of uploads in one
/// frame is the stutter the user sees; holding refreshes to the next frame (<c>--texture-convert-once</c>) could bunch
/// them, and this tells whether it does. On the sample line with or without the option.
/// </summary>
internal static class TextureUploadFrames
{
    private const double MillisecondsPerSecond = 1000.0;
    private const int MebibyteShift = 20;

    /// <summary>Bucket upper bounds in ms of upload time a frame; frames past the last count in one more bucket.</summary>
    private static readonly double[] Bounds = [1, 4, 16, 64, 256];

    private static readonly long[] Frames = new long[Bounds.Length + 1];
    private static long _ticks;
    private static long _bytes;
    private static long _worstTicks;
    private static long _worstBytes;
    private static long _frame = long.MinValue;

    /// <summary>An upload of this frame.</summary>
    public static void Add(long ticks, ulong bytes)
    {
        Interlocked.Add(ref _ticks, ticks);
        Interlocked.Add(ref _bytes, (long)bytes);
    }

    /// <summary>A new frame (the present count): the last one's totals go into their bucket.</summary>
    public static void Frame(long frame)
    {
        if (Interlocked.Exchange(ref _frame, frame) == frame)
        {
            return;
        }

        long ticks = Interlocked.Exchange(ref _ticks, 0);
        long bytes = Interlocked.Exchange(ref _bytes, 0);
        double milliseconds = ticks * MillisecondsPerSecond / Stopwatch.Frequency;
        int bucket = 0;

        while (bucket < Bounds.Length && milliseconds >= Bounds[bucket])
        {
            bucket++;
        }

        Interlocked.Increment(ref Frames[bucket]);

        if (ticks > Interlocked.Read(ref _worstTicks))
        {
            Interlocked.Exchange(ref _worstTicks, ticks);
            Interlocked.Exchange(ref _worstBytes, bytes);
        }
    }

    /// <summary>The sample line's fragment.</summary>
    public static string Summary()
    {
        var labels = Bounds.Select(b => $"<{b}").Append($">={Bounds[^1]}").ToArray();
        var counts = labels.Select((label, i) => $"{label} {Interlocked.Read(ref Frames[i])}");
        double worst = Interlocked.Read(ref _worstTicks) * MillisecondsPerSecond / Stopwatch.Frequency;

        return $"; texture upload ms a frame: {string.Join(", ", counts)}; worst {worst:F0} ms ({Interlocked.Read(ref _worstBytes) >> MebibyteShift} MiB)";
    }
}
