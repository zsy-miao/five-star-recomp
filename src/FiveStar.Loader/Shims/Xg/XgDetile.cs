// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Numerics;
using System.Runtime.CompilerServices;

namespace FiveStar.Loader.Shims.Xg;

/// <summary>
/// The rows of a 2D block-swizzled mip (not in the tail) copied out of the console layout, run by run: the low index
/// bits a swizzle gives to x make runs of elements that lie next to each other in memory, so a run is one copy, and each
/// block's address and each row's y bits are worked out once instead of per element (<see cref="XgAddress.Element"/>
/// per element took seconds for a 5808x5808 texture on a game thread). A mip of <see cref="ParallelBytes"/> or more is
/// split by rows over the thread pool. The bytes are the same as <see cref="XgCopier.From"/> element by element.
/// </summary>
internal static unsafe class XgDetile
{
    /// <summary>A mip's rows are split over threads from this many bytes of rows on.</summary>
    public const ulong ParallelBytes = 4UL << 20;

    /// <summary>Rows one thread copies at a time.</summary>
    private const uint RowsPerPart = 64;

    /// <summary>Copies the rows of mip <paramref name="mipIndex"/>, slice <paramref name="slice"/>, to <paramref name="linear"/>.</summary>
    public static void Rows(in XgPlane plane, int mipIndex, int slice, byte* resource, byte* linear, uint rowPitch)
    {
        uint height = plane.Mips[mipIndex].HeightElements;

        if ((ulong)height * rowPitch < ParallelBytes)
        {
            CopyRows(plane, mipIndex, slice, resource, linear, rowPitch, 0, height);

            return;
        }

        var copy = plane;
        nint source = (nint)resource;
        nint target = (nint)linear;
        int parts = (int)((height + RowsPerPart - 1) / RowsPerPart);

        Parallel.For(0, parts, part =>
        {
            uint first = (uint)part * RowsPerPart;
            CopyRows(copy, mipIndex, slice, (byte*)source, (byte*)target, rowPitch, first, Math.Min(height, first + RowsPerPart));
        });
    }

    /// <summary>Rows <paramref name="first"/> to <paramref name="end"/> (exclusive) of the mip.</summary>
    private static void CopyRows(in XgPlane plane, int mipIndex, int slice, byte* resource, byte* linear, uint rowPitch, uint first, uint end)
    {
        ref readonly XgMip mip = ref plane.Mips[mipIndex];
        var swizzle = plane.Swizzle;
        uint tileWidth = (uint)swizzle.TileWidth;
        uint tileHeight = (uint)swizzle.TileHeight;
        uint elementBytes = (uint)plane.BytesPerElement;
        ulong blockBytes = (ulong)plane.BlockBytes;

        ulong blocksPerRow = mip.PitchElements / tileWidth;

        // Elements in a run: the low index bits that are x bits, at most the block's width.
        uint run = Math.Min(1u << BitOperations.TrailingZeroCount(~swizzle.XMask), tileWidth);
        uint runs = tileWidth / run;
        uint* xIndex = stackalloc uint[(int)runs];

        for (uint i = 0; i < runs; i++)
        {
            xIndex[i] = swizzle.Index(i * run, 0);
        }

        byte* mipStart = resource + plane.Offset + ((ulong)slice * plane.SliceStride) + mip.Offset;

        for (uint y = first; y < end; y++)
        {
            uint yIndex = swizzle.Index(0, y % tileHeight);
            byte* blockRow = mipStart + ((ulong)(y / tileHeight) * blocksPerRow * blockBytes);
            byte* row = linear + ((ulong)y * rowPitch);

            for (uint x = 0; x < mip.WidthElements; x += run)
            {
                uint inBlock = x % tileWidth;
                byte* element = blockRow + ((ulong)(x / tileWidth) * blockBytes) + ((ulong)(xIndex[inBlock / run] | yIndex) * elementBytes);
                uint count = Math.Min(run, mip.WidthElements - x);
                Unsafe.CopyBlockUnaligned(row + ((ulong)x * elementBytes), element, count * elementBytes);
            }
        }
    }
}
