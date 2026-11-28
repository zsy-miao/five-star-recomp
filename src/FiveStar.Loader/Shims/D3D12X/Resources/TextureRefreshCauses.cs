// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Why textures were uploaded: each texture collects the causes that marked its pages since its last refresh
/// (<see cref="GpuTexture.MarkCause"/>), and the bytes a partial refresh uploads count for each of them. Whole fills
/// (a texture made, or refilled whole) count apart, and a second upload of a texture in the same frame counts as a
/// repeat: the measure of uploads a refresh could have saved by waiting for the rest of a stream.
/// </summary>
internal static class TextureRefreshCauses
{
    /// <summary>A write reported: DirectStorage, a page mapped.</summary>
    public const int Reported = 1;

    /// <summary>A slot-70 view's check of a polled texture.</summary>
    public const int View = 2;

    /// <summary>The frame check of a CPU-mapped texture.</summary>
    public const int Watched = 4;

    /// <summary>A write guard's hit.</summary>
    public const int Guard = 8;

    /// <summary>The self-check found it changed.</summary>
    public const int SelfCheck = 16;

    private const int MebibyteShift = 20;

    private static readonly string[] Names = ["reported", "view", "watched", "guard", "self-check"];
    private static readonly long[] Bytes = new long[Names.Length];
    private static long _whole;
    private static long _repeats;
    private static long _frame;

    /// <summary>The present count <see cref="Frame"/> set last.</summary>
    public static long CurrentFrame => Volatile.Read(ref _frame);

    /// <summary>The present count, for repeats; set once a frame.</summary>
    public static void Frame(long frame)
    {
        Volatile.Write(ref _frame, frame);
    }

    /// <summary>A partial refresh of <paramref name="texture"/> marked for <paramref name="causes"/> uploaded <paramref name="bytes"/>.</summary>
    public static void Uploaded(GpuTexture texture, int causes, ulong bytes)
    {
        for (int i = 0; i < Names.Length; i++)
        {
            if ((causes & (1 << i)) != 0)
            {
                Interlocked.Add(ref Bytes[i], (long)bytes);
            }
        }

        long frame = Volatile.Read(ref _frame);

        if (Interlocked.Exchange(ref texture.UploadedFrame, frame) == frame)
        {
            Interlocked.Increment(ref _repeats);
        }
    }

    /// <summary>A whole fill uploaded <paramref name="bytes"/>.</summary>
    public static void Whole(ulong bytes)
    {
        Interlocked.Add(ref _whole, (long)bytes);
    }

    /// <summary>The sample line's fragment.</summary>
    public static string Summary()
    {
        var parts = Names.Select((name, i) => $"{name} {Interlocked.Read(ref Bytes[i]) >> MebibyteShift} MiB");

        return $"; texture uploads by cause: {string.Join(", ", parts)}; whole fills {Interlocked.Read(ref _whole) >> MebibyteShift} MiB; {Interlocked.Read(ref _repeats)} partial refreshes of a texture already uploaded that frame";
    }
}
