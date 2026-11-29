// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// The compute program of <see cref="GpuDetiles"/>: one thread per dword of a run of game memory (root view t0, the
/// run's first byte), which it reads once, places at the element its offset holds in the texture's console layout
/// (<see cref="Xg.XgAddress.Element"/> turned round: block, then the block swizzle's x and y bits) and stores into the
/// row-major scratch (u0) at the desktop copy footprint's row pitch. An element of under 4 bytes shares its dword with
/// the next elements in x, which the layout's lowest index bits are (<see cref="GpuDetileShape.TryOf"/> checks it). A
/// dword past the mip's width or height is not stored: the scratch holds only the texture.
/// </summary>
internal static unsafe class GpuDetileProgram
{
    /// <summary>Root constants (<see cref="GpuDetileShape"/> and the run).</summary>
    public const uint Constants = 16;
    public const uint StartConstant = 0;
    public const uint DwordsConstant = 1;
    public const uint ElementConstant = 2;
    public const uint BlockConstant = 3;
    public const uint TileWidthConstant = 4;
    public const uint TileHeightConstant = 5;
    public const uint TilesPerRowConstant = 6;
    public const uint XMaskConstant = 7;
    public const uint YMaskConstant = 8;
    public const uint SwapConstant = 9;
    public const uint WidthConstant = 10;
    public const uint HeightConstant = 11;
    public const uint RowPitchConstant = 12;
    public const uint LinearPitchConstant = 13;

    /// <summary>Root parameters: the constants, the run, the scratch.</summary>
    public const uint ConstantsParameter = 0;
    public const uint RunParameter = 1;
    public const uint ScratchParameter = 2;

    /// <summary>Threads of a group, and the most groups of one dispatch (D3D12's limit per dimension).</summary>
    public const uint GroupThreads = 64;
    public const uint MaxGroups = 65535;

    private const int CreateComputePipelineSlot = 11;
    private const int CreateRootSignatureSlot = 16;

    private const string Source = """
        #define RS "RootConstants(num32BitConstants=16, b0), SRV(t0), UAV(u0)"
        cbuffer Detile : register(b0) {
            uint start; uint dwords; uint elementLog2; uint blockLog2;
            uint tileWidthLog2; uint tileHeightLog2; uint tilesPerRow; uint xMask;
            uint yMask; uint swapLowY; uint width; uint height;
            uint rowPitch; uint linearPitch; uint unused0; uint unused1;
        };
        ByteAddressBuffer run : register(t0);
        RWByteAddressBuffer scratch : register(u0);
        uint Extract(uint value, uint mask) {
            uint result = 0u;
            uint bit = 0u;
            [loop] for (uint rest = mask; rest != 0u; rest &= rest - 1u) {
                if ((value & (rest & (0u - rest))) != 0u) result |= 1u << bit;
                bit++;
            }
            return result;
        }
        [RootSignature(RS)]
        [numthreads(64, 1, 1)]
        void main(uint3 id : SV_DispatchThreadID) {
            if (id.x >= dwords) return;
            uint at = start + id.x * 4u;
            uint x;
            uint y;
            uint inElement;
            if (blockLog2 == 0u) {
                y = at / linearPitch;
                uint inRow = at - y * linearPitch;
                x = inRow >> elementLog2;
                inElement = inRow & ((1u << elementLog2) - 1u);
            } else {
                uint tile = at >> blockLog2;
                uint inside = at & ((1u << blockLog2) - 1u);
                uint index = inside >> elementLog2;
                inElement = inside & ((1u << elementLog2) - 1u);
                uint tileY = Extract(index, yMask);
                if (swapLowY != 0u) tileY = (tileY & ~3u) | ((tileY & 1u) << 1) | ((tileY >> 1) & 1u);
                x = ((tile % tilesPerRow) << tileWidthLog2) + Extract(index, xMask);
                y = ((tile / tilesPerRow) << tileHeightLog2) + tileY;
            }
            if (x >= width || y >= height) return;
            scratch.Store(y * rowPitch + (x << elementLog2) + inElement, run.Load(id.x * 4u));
        }
        """;

    private static readonly object Gate = new();
    private static readonly Guid RootSignatureIid = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
    private static readonly Guid PipelineIid = new("765a30f3-f624-4c6f-a828-ace948622445");
    private static nint _root;
    private static nint _pipeline;
    private static bool _failed;

    /// <summary>The root signature and pipeline, made on first use on <paramref name="device"/>; false when they cannot be.</summary>
    public static bool Ready(nint device, out nint root, out nint pipeline)
    {
        lock (Gate)
        {
            if (_pipeline == 0 && !_failed)
            {
                _failed = !Create(device);
            }

            (root, pipeline) = (_root, _pipeline);

            return _pipeline != 0;
        }
    }

    private static bool Create(nint device)
    {
        nint code = Compile();

        if (device == 0 || code == 0)
        {
            return false;
        }

        byte* bytes = ((delegate* unmanaged<nint, byte*>)ComObject.Slot(code, IndirectClampNative.BlobPointerSlot))(code);
        nuint size = ((delegate* unmanaged<nint, nuint>)ComObject.Slot(code, IndirectClampNative.BlobSizeSlot))(code);
        Guid rootIid = RootSignatureIid;
        nint root = 0;
        int hr = ((delegate* unmanaged<nint, uint, byte*, nuint, Guid*, nint*, int>)ComObject.Slot(device, CreateRootSignatureSlot))(device, 0, bytes, size, &rootIid, &root);
        nint pipeline = 0;

        if (!HResult.Failed(hr))
        {
            nint* description = stackalloc nint[] { root, (nint)bytes, (nint)size, 0, 0, 0, 0 };
            Guid pipelineIid = PipelineIid;
            hr = ((delegate* unmanaged<nint, nint*, Guid*, nint*, int>)ComObject.Slot(device, CreateComputePipelineSlot))(device, description, &pipelineIid, &pipeline);
            QueueProgress.Name(pipeline, "loader:gpu-detile");
        }

        ComObject.Release(code);

        if (HResult.Failed(hr))
        {
            ShimContext.Runtime.Log.Warn($"[d3d12_xs] GPU detile: no program ({HResult.Format(hr)}); CPU-mapped textures are detiled on the CPU");

            return false;
        }

        _root = root;
        _pipeline = pipeline;

        return true;
    }

    private static nint Compile()
    {
        byte[] source = Encoding.ASCII.GetBytes(Source);
        byte[] entry = Encoding.ASCII.GetBytes("main\0");
        byte[] target = Encoding.ASCII.GetBytes("cs_5_1\0");
        byte[] name = Encoding.ASCII.GetBytes("gpu_detile\0");

        nint code = 0;
        nint errors = 0;
        int hr;

        fixed (byte* text = source, main = entry, profile = target, file = name)
        {
            hr = IndirectClampNative.D3DCompile(text, (nuint)source.Length, file, 0, 0, main, profile, 0, 0, &code, &errors);
        }

        if (errors != 0)
        {
            byte* message = ((delegate* unmanaged<nint, byte*>)ComObject.Slot(errors, IndirectClampNative.BlobPointerSlot))(errors);
            nuint length = ((delegate* unmanaged<nint, nuint>)ComObject.Slot(errors, IndirectClampNative.BlobSizeSlot))(errors);
            ShimContext.Runtime.Log.Warn($"[d3d12_xs] GPU detile: {Encoding.ASCII.GetString(message, (int)length).Trim()}");
            ComObject.Release(errors);
        }

        if (HResult.Failed(hr))
        {
            return 0;
        }

        return code;
    }
}
