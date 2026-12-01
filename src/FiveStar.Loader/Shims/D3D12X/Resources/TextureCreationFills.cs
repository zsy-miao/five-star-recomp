// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// What the fills made when the game makes a texture (slot 133, a slot-70 view's texture) upload: their bytes, those of
/// pages all zero at the time (memory nothing has written yet, or a page mapped nowhere), and those uploaded again later
/// by a refresh (the data landing after the texture was made), within a frame of the fill or later. On the sample line.
/// </summary>
internal static unsafe class TextureCreationFills
{
    private const int MebibyteShift = 20;

    private static readonly ConcurrentDictionary<ulong, ulong> ZeroHashes = new();
    private static readonly byte* Zeros = (byte*)NativeMemory.AllocZeroed((nuint)GpuTexture.PageBytes);

    /// <summary>The kinds of texture a creation fill fills: one the game placed (slot 133), one made for a view (slot 70).</summary>
    private const int Placed = 1;
    private const int ForView = 2;

    /// <summary>By kind, at kind - 1: the fills, their bytes, and those of pages all zero.</summary>
    private static readonly long[] KindFills = new long[ForView];
    private static readonly long[] KindBytes = new long[ForView];
    private static readonly long[] KindZeroBytes = new long[ForView];

    /// <summary>The kind of the creation fill this thread is making; 0 for none.</summary>
    [ThreadStatic]
    private static int _creating;

    private static long _bytes;
    private static long _zeroBytes;
    private static long _again;
    private static long _againZero;
    private static long _againSoon;

    /// <summary>
    /// Runs <paramref name="fill"/> as a creation fill on this thread, of a texture made for a view
    /// (<paramref name="forView"/>) or one the game placed.
    /// </summary>
    public static void Creating(bool forView, Action fill)
    {
        int before = _creating;
        _creating = Placed;

        if (forView)
        {
            _creating = ForView;
        }

        try
        {
            fill();
        }
        finally
        {
            _creating = before;
        }
    }

    /// <summary>A whole fill of <paramref name="texture"/> with page hashes <paramref name="pages"/> was uploaded; counted when it is a creation fill.</summary>
    public static void Filled(GpuTexture texture, ulong[] pages)
    {
        int kind = _creating;

        if (kind == 0)
        {
            return;
        }

        ulong zero = 0;

        for (int page = 0; page < pages.Length; page++)
        {
            ulong length = TextureRefreshWorker.PageRange(texture, page).Length;

            if (pages[page] == ZeroHash(length))
            {
                zero += length;
            }
        }

        Interlocked.Increment(ref KindFills[kind - 1]);
        Interlocked.Add(ref KindBytes[kind - 1], (long)texture.Size);
        Interlocked.Add(ref KindZeroBytes[kind - 1], (long)zero);

        Interlocked.Add(ref _bytes, (long)texture.Size);
        Interlocked.Add(ref _zeroBytes, (long)zero);
        Volatile.Write(ref texture.CreationZeroBytes, (long)zero);
        Volatile.Write(ref texture.CreationFrame, TextureRefreshCauses.CurrentFrame);
        Volatile.Write(ref texture.CreationBytes, (long)texture.Size);
    }

    /// <summary>A refresh uploaded <paramref name="texture"/> again: its creation fill counts as made again, once.</summary>
    public static void Again(GpuTexture texture)
    {
        long bytes = Interlocked.Exchange(ref texture.CreationBytes, 0);

        if (bytes == 0)
        {
            return;
        }

        Interlocked.Add(ref _again, bytes);
        Interlocked.Add(ref _againZero, Volatile.Read(ref texture.CreationZeroBytes));

        if (TextureRefreshCauses.CurrentFrame - Volatile.Read(ref texture.CreationFrame) <= 1)
        {
            Interlocked.Add(ref _againSoon, bytes);
        }
    }

    /// <summary>The sample line's fragment.</summary>
    public static string Summary()
    {
        string kinds = $"{Kind(ForView)} of views' textures, {Kind(Placed)} of placed textures";

        return $"; creation fills: {Interlocked.Read(ref _bytes) >> MebibyteShift} MiB ({Interlocked.Read(ref _zeroBytes) >> MebibyteShift} MiB in pages all zero), {Interlocked.Read(ref _again) >> MebibyteShift} MiB of them uploaded again by a refresh ({Interlocked.Read(ref _againSoon) >> MebibyteShift} MiB within a frame; {Interlocked.Read(ref _againZero) >> MebibyteShift} MiB of their pages were all zero); creation fills by kind: {kinds}";
    }

    /// <summary>"N fills, X MiB (Y MiB all zero)" of one kind.</summary>
    private static string Kind(int kind)
    {
        return $"{Interlocked.Read(ref KindFills[kind - 1])} fills, {Interlocked.Read(ref KindBytes[kind - 1]) >> MebibyteShift} MiB ({Interlocked.Read(ref KindZeroBytes[kind - 1]) >> MebibyteShift} MiB all zero)";
    }

    /// <summary>The page hashes of <paramref name="texture"/> with every byte zero, without reading anything.</summary>
    public static ulong[] ZeroPages(GpuTexture texture)
    {
        var pages = new ulong[texture.Pages];

        for (int page = 0; page < pages.Length; page++)
        {
            pages[page] = ZeroHash(TextureRefreshWorker.PageRange(texture, page).Length);
        }

        return pages;
    }

    /// <summary>Whether every page of <paramref name="pages"/> (the hashes of <paramref name="texture"/>'s bytes) is all zero.</summary>
    public static bool AllZero(GpuTexture texture, ulong[] pages)
    {
        for (int page = 0; page < pages.Length; page++)
        {
            if (pages[page] != ZeroHash(TextureRefreshWorker.PageRange(texture, page).Length))
            {
                return false;
            }
        }

        return true;
    }

    private static ulong ZeroHash(ulong length)
    {
        return ZeroHashes.GetOrAdd(length, static size => ContentHash.Of(Zeros, size));
    }
}
