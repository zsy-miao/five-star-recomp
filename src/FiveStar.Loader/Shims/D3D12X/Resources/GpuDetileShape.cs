// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Numerics;
using FiveStar.Loader.Shims.Xg;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// The console layout of a texture <see cref="GpuDetileProgram"/> can detile: a 2D texture of one plane, one mip and
/// one slice outside a mip tail, linear or in a 2D block swizzle, with elements of 1 to 16 bytes. The video planes
/// (R8, 64 KB blocks) are such textures. <see cref="MipStart"/> and <see cref="MipBytes"/> are the mip's bytes from the
/// texture's start.
/// </summary>
internal readonly struct GpuDetileShape
{
    /// <summary>D3D12_RESOURCE_DIMENSION_TEXTURE2D (d3d12.h).</summary>
    private const int Texture2D = 3;

    /// <summary>log2 of the bytes one thread moves (a dword) and of the largest element (16 bytes).</summary>
    private const int DwordLog2 = 2;
    private const int MaxElementLog2 = 4;

    public uint ElementLog2 { get; init; }

    /// <summary>log2 of the block bytes; 0 for a linear layout.</summary>
    public uint BlockLog2 { get; init; }

    public uint TileWidthLog2 { get; init; }

    public uint TileHeightLog2 { get; init; }

    public uint TilesPerRow { get; init; }

    public uint XMask { get; init; }

    public uint YMask { get; init; }

    public bool SwapLowY { get; init; }

    public uint Width { get; init; }

    public uint Height { get; init; }

    /// <summary>Bytes of a row of a linear layout.</summary>
    public uint LinearPitch { get; init; }

    public ulong MipStart { get; init; }

    public ulong MipBytes { get; init; }

    /// <summary>The shape of <paramref name="texture"/>'s layout; false when the program cannot detile it.</summary>
    public static bool TryOf(GpuTexture texture, out GpuDetileShape shape)
    {
        shape = default;
        var layout = texture.Layout;

        if (texture.Console.Dimension != Texture2D || layout.PlaneCount != 1)
        {
            return false;
        }

        ref readonly var plane = ref layout.Planes[0];

        if (plane.MipCount != 1 || plane.Slices != 1 || plane.Thick || plane.Mips[0].InTail != 0 || !BitOperations.IsPow2(plane.BytesPerElement))
        {
            return false;
        }

        int elementLog2 = BitOperations.Log2((uint)plane.BytesPerElement);

        if (elementLog2 > MaxElementLog2)
        {
            return false;
        }

        if (plane.BlockBytes == 0)
        {
            return Linear(plane, (uint)elementLog2, out shape);
        }

        return Swizzled(plane, (uint)elementLog2, out shape);
    }

    private static bool Linear(in XgPlane plane, uint elementLog2, out GpuDetileShape shape)
    {
        ref readonly var mip = ref plane.Mips[0];
        uint pitch = mip.PitchElements << (int)elementLog2;
        ulong start = plane.Offset + mip.Offset;
        shape = default;

        if (pitch == 0 || pitch % (1u << DwordLog2) != 0 || start % (1u << DwordLog2) != 0)
        {
            return false;
        }

        shape = Common(plane, elementLog2) with { LinearPitch = pitch };

        return true;
    }

    private static bool Swizzled(in XgPlane plane, uint elementLog2, out GpuDetileShape shape)
    {
        ref readonly var mip = ref plane.Mips[0];
        var swizzle = plane.Swizzle;
        shape = default;

        // Under 4 bytes an element shares its dword with its next ones: they must be the next in x.
        uint shared = (1u << (DwordLog2 - (int)Math.Min(elementLog2, DwordLog2))) - 1;

        if (!BitOperations.IsPow2(plane.BlockBytes) || swizzle.ZMask != 0 || (swizzle.XMask & shared) != shared
            || mip.PitchElements % (uint)swizzle.TileWidth != 0 || (plane.Offset + mip.Offset) % (ulong)plane.BlockBytes != 0)
        {
            return false;
        }

        shape = Common(plane, elementLog2) with
        {
            BlockLog2 = (uint)BitOperations.Log2((uint)plane.BlockBytes),
            TileWidthLog2 = (uint)BitOperations.Log2((uint)swizzle.TileWidth),
            TileHeightLog2 = (uint)BitOperations.Log2((uint)swizzle.TileHeight),
            TilesPerRow = mip.PitchElements / (uint)swizzle.TileWidth,
            XMask = swizzle.XMask,
            YMask = swizzle.YMask,
            SwapLowY = swizzle.LowYSwapped,
        };

        return true;
    }

    private static GpuDetileShape Common(in XgPlane plane, uint elementLog2)
    {
        ref readonly var mip = ref plane.Mips[0];

        return new GpuDetileShape
        {
            ElementLog2 = elementLog2,
            Width = mip.WidthElements,
            Height = mip.HeightElements,
            MipStart = plane.Offset + mip.Offset,
            MipBytes = mip.Size,
        };
    }

    /// <summary>Writes the shape's root constants (the run's, the start and dword count, are the caller's).</summary>
    public unsafe void Write(uint* constants, uint rowPitch)
    {
        constants[GpuDetileProgram.ElementConstant] = ElementLog2;
        constants[GpuDetileProgram.BlockConstant] = BlockLog2;
        constants[GpuDetileProgram.TileWidthConstant] = TileWidthLog2;
        constants[GpuDetileProgram.TileHeightConstant] = TileHeightLog2;

        // The block swizzle.
        constants[GpuDetileProgram.TilesPerRowConstant] = TilesPerRow;
        constants[GpuDetileProgram.XMaskConstant] = XMask;
        constants[GpuDetileProgram.YMaskConstant] = YMask;
        constants[GpuDetileProgram.SwapConstant] = SwapLowY ? 1u : 0u;

        // The texture and the scratch's rows.
        constants[GpuDetileProgram.WidthConstant] = Width;
        constants[GpuDetileProgram.HeightConstant] = Height;
        constants[GpuDetileProgram.RowPitchConstant] = rowPitch;
        constants[GpuDetileProgram.LinearPitchConstant] = LinearPitch;
    }
}
