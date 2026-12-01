// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using FiveStar.Graphics;
using FiveStar.Graphics.Rendering;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Binding;
using Vortice.Direct3D12;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// A probe of the machine's adapter, run only with FIVESTAR_RATE_PROBE=&lt;result file&gt;: the time of one compute
/// dispatch of 67 million shader stores (and of 67 million loads) at scattered offsets of a 256 MiB buffer, by where
/// the buffer lives: a default heap, a GPU upload heap, a reserved buffer whose tiles sit on one of the two or half
/// on each, and write-combined system memory. Wall time around the submission, the median of five runs.
/// </summary>
[Collection(nameof(GpuUploadHeapsTests))]
public sealed unsafe class HeapRateProbeTests
{
    private const string Source = """
        RWByteAddressBuffer target : register(u0);
        RWByteAddressBuffer sink : register(u1);
        cbuffer Constants : register(b0) { uint mode; uint mask; };
        [numthreads(64, 1, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            uint index = id.y * 65536 + id.x;
            uint h = index * 2654435761u;
            h ^= h >> 15;
            uint at = (h & mask) * 4;
            if (mode == 0) { target.Store(at, index); }
            else if (mode == 1) { sink.Store((index & 0xffff) * 4, target.Load(at)); }
            else { target.Store((index & mask) * 4, index); }
        }
        """;

    private const ulong Tile = 0x10000;
    private const ulong BufferBytes = 256UL << 20;
    private const uint GroupsX = 1024;
    private const uint GroupsY = 1024;
    private const int Runs = 5;
    private const int Constants = 2;
    private const int BlobPointerSlot = 3;
    private const int BlobSizeSlot = 4;

    /// <summary>ID3D12Device::CreateHeap, CreateReservedResource; ID3D12CommandQueue::UpdateTileMappings (d3d12.h).</summary>
    private const int CreateHeapSlot = 28;
    private const int CreateReservedResourceSlot = 30;
    private const int UpdateTileMappingsSlot = 8;

    private const int OnlyBuffers = 0xC0;
    private const int UnorderedAccess = 0x4;
    private const int RowMajor = 1;
    private const int DefaultHeap = 1;

    private static readonly Guid HeapIid = new("6b3b2502-6e51-45b3-90ee-9884265e8df3");
    private static readonly Guid ResourceIid = new("696442be-a72e-4059-bc79-5b5c98040fad");

    [Fact]
    public void Probe_the_adapter()
    {
        string? file = Environment.GetEnvironmentVariable("FIVESTAR_RATE_PROBE");

        if (string.IsNullOrEmpty(file))
        {
            return;
        }

        using var gpu = new GpuDevice(0, debugLayer: false);
        nint device = gpu.Device.NativePointer;
        File.AppendAllText(file, $"== {gpu.AdapterName}: one dispatch of {GroupsX * GroupsY * 64} threads over a {BufferBytes >> 20} MiB buffer, ms (median of {Runs})\n");

        using var root = Root(gpu.Device);
        using var pipeline = gpu.Device.CreateComputePipelineState<ID3D12PipelineState>(new ComputePipelineStateDescription { RootSignature = root, ComputeShader = Compile() });
        using var sink = gpu.Device.CreateCommittedResource(new Vortice.Direct3D12.HeapProperties(HeapType.Default), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(Tile * 4, ResourceFlags.AllowUnorderedAccess), ResourceStates.Common);

        foreach (string home in new[] { "default heap, placed", "GPU upload heap, placed", "reserved, tiles on a default heap", "reserved, tiles on a GPU upload heap", "reserved, half its tiles on each", "write-combined system memory" })
        {
            using var context = new CommandContext(gpu.Device);
            nint target = Make(device, context, home);

            if (target == 0)
            {
                File.AppendAllText(file, $"{home}: not made\n");

                continue;
            }

            string stores = Time(context, root, pipeline, target, sink, 0);
            string loads = Time(context, root, pipeline, target, sink, 1);
            string inOrder = Time(context, root, pipeline, target, sink, 2);
            File.AppendAllText(file, $"{home}: scattered stores {stores}, scattered loads {loads}, stores in order {inOrder}; device removed {gpu.Removed}\n");
        }
    }

    /// <summary>The buffer in its home; 0 when a step is refused.</summary>
    private static nint Make(nint device, CommandContext context, string home)
    {
        if (home == "write-combined system memory")
        {
            return DesktopCalls.CreateBuffer(device, new Shims.D3D12X.Binding.HeapProperties { Type = Shims.D3D12X.Binding.HeapProperties.Custom, CpuPageProperty = Shims.D3D12X.Binding.HeapProperties.WriteCombine, MemoryPool = Shims.D3D12X.Binding.HeapProperties.SystemPool }, BufferBytes, UnorderedAccess, 0);
        }

        nint card = home.Contains("default", StringComparison.Ordinal) || home.Contains("half", StringComparison.Ordinal) ? Heap(device, DefaultHeap) : 0;
        nint upload = home.Contains("upload", StringComparison.Ordinal) || home.Contains("half", StringComparison.Ordinal) ? Heap(device, GpuUploadHeaps.GpuUpload) : 0;
        nint either = card == 0 ? upload : card;

        if (home.EndsWith("placed", StringComparison.Ordinal))
        {
            return DesktopCalls.CreatePlacedBuffer(device, either, 0, BufferBytes, UnorderedAccess, 0);
        }

        nint reserved = Reserved(device);
        uint tiles = (uint)(BufferBytes / Tile);

        if (reserved == 0 || (card == 0 && upload == 0))
        {
            return 0;
        }

        if (card != 0 && upload != 0)
        {
            // Alternate 16-tile (1 MiB) stripes, as a split along buffers inside one range would be.
            MapStripes(context, reserved, card, 0);
            MapStripes(context, reserved, upload, 1);
        }
        else
        {
            MapTiles(context, reserved, 0, tiles, either, 0);
        }

        context.ExecuteAndWait();

        return reserved;
    }

    /// <summary>Every other 16-tile stripe of the buffer (from stripe <paramref name="first"/>) onto the same tiles of <paramref name="heap"/>, in one call.</summary>
    private static void MapStripes(CommandContext context, nint resource, nint heap, uint first)
    {
        const uint stripe = 16;
        uint stripes = (uint)(BufferBytes / Tile) / stripe / 2;

        var starts = new TileCoordinate[stripes];
        var sizes = new TileRegion[stripes];
        int[] flags = new int[stripes];
        uint[] offsets = new uint[stripes];
        uint[] counts = new uint[stripes];

        for (uint i = 0; i < stripes; i++)
        {
            uint tile = ((i * 2) + first) * stripe;
            starts[i] = new TileCoordinate { X = tile };
            sizes[i] = new TileRegion { NumTiles = stripe };
            offsets[i] = tile;
            counts[i] = stripe;
        }

        nint queue = context.Queue.NativePointer;

        fixed (TileCoordinate* s = starts)
        fixed (TileRegion* z = sizes)
        fixed (int* f = flags)
        fixed (uint* o = offsets, c = counts)
        {
            ((delegate* unmanaged<nint, nint, uint, TileCoordinate*, TileRegion*, nint, uint, int*, uint*, uint*, int, void>)ComObject.Slot(queue, UpdateTileMappingsSlot))(queue, resource, stripes, s, z, heap, stripes, f, o, c, 0);
        }
    }

    private static void MapTiles(CommandContext context, nint resource, uint first, uint tiles, nint heap, uint heapTile)
    {
        var start = new TileCoordinate { X = first };
        var size = new TileRegion { NumTiles = tiles };
        int flags = 0;
        uint count = tiles;
        nint queue = context.Queue.NativePointer;
        ((delegate* unmanaged<nint, nint, uint, TileCoordinate*, TileRegion*, nint, uint, int*, uint*, uint*, int, void>)ComObject.Slot(queue, UpdateTileMappingsSlot))(queue, resource, 1, &start, &size, heap, 1, &flags, &heapTile, &count, 0);
    }

    /// <summary>"m ms (a to b)" of <see cref="Runs"/> dispatches in the given mode, after one that is not timed.</summary>
    private static string Time(CommandContext context, ID3D12RootSignature root, ID3D12PipelineState pipeline, nint target, ID3D12Resource sink, uint mode)
    {
        var times = new List<double>();
        ulong address = DesktopCalls.GpuAddress(target);
        uint* constants = stackalloc uint[] { mode, (uint)(BufferBytes / sizeof(uint)) - 1 };

        for (int run = 0; run <= Runs; run++)
        {
            var list = context.List;
            list.SetComputeRootSignature(root);
            list.SetPipelineState(pipeline);
            list.SetComputeRoot32BitConstants(0, Constants, constants, 0);
            list.SetComputeRootUnorderedAccessView(1, address);

            list.SetComputeRootUnorderedAccessView(2, sink.GPUVirtualAddress);
            list.Dispatch(GroupsX, GroupsY, 1);
            long start = Stopwatch.GetTimestamp();
            context.ExecuteAndWait();

            if (run > 0)
            {
                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }

        times.Sort();

        return string.Create(CultureInfo.InvariantCulture, $"{times[Runs / 2]:F1} ({times[0]:F1} to {times[^1]:F1})");
    }

    private static ID3D12RootSignature Root(ID3D12Device device)
    {
        RootParameter1[] parameters =
        [
            new(new RootConstants(0, 0, Constants), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor1(0, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor1(1, 0), ShaderVisibility.All),
        ];

        return device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None, parameters));
    }

    private static nint Heap(nint device, int type)
    {
        var description = new HeapDescription { SizeInBytes = BufferBytes, Properties = new Shims.D3D12X.Binding.HeapProperties { Type = type, CreationNodeMask = 1, VisibleNodeMask = 1 }, Alignment = Tile, Flags = OnlyBuffers };
        Guid iid = HeapIid;
        nint heap = 0;
        _ = ((delegate* unmanaged<nint, HeapDescription*, Guid*, nint*, int>)ComObject.Slot(device, CreateHeapSlot))(device, &description, &iid, &heap);

        return heap;
    }

    private static nint Reserved(nint device)
    {
        var description = new Shims.D3D12X.ResourceDescription { Dimension = Shims.D3D12X.ResourceDescription.BufferDimension, Width = BufferBytes, Height = 1, DepthOrArraySize = 1, MipLevels = 1, SampleCount = 1, Layout = RowMajor, Flags = UnorderedAccess };
        Guid iid = ResourceIid;
        nint resource = 0;
        _ = ((delegate* unmanaged<nint, Shims.D3D12X.ResourceDescription*, int, void*, Guid*, nint*, int>)ComObject.Slot(device, CreateReservedResourceSlot))(device, &description, 0, null, &iid, &resource);

        return resource;
    }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern int D3DCompile(byte* source, nuint size, string? name, nint defines, nint include, string entry, string target, uint flags, uint effectFlags, out nint code, out nint errors);

    private static byte[] Compile()
    {
        byte[] text = Encoding.ASCII.GetBytes(Source);

        fixed (byte* source = text)
        {
            int hr = D3DCompile(source, (nuint)text.Length, null, 0, 0, "main", "cs_5_0", 0, 0, out nint code, out nint errors);

            if (hr < 0)
            {
                throw new InvalidOperationException($"compute shader: 0x{hr:x8} {Marshal.PtrToStringAnsi(BlobData(errors))}");
            }

            var bytes = new ReadOnlySpan<byte>((void*)BlobData(code), (int)BlobSize(code)).ToArray();
            Marshal.Release(code);

            return bytes;
        }
    }

    private static nint BlobData(nint blob)
    {
        return ((delegate* unmanaged<nint, nint>)(*(nint**)blob)[BlobPointerSlot])(blob);
    }

    private static nuint BlobSize(nint blob)
    {
        return ((delegate* unmanaged<nint, nuint>)(*(nint**)blob)[BlobSizeSlot])(blob);
    }

    /// <summary>D3D12_HEAP_DESC (d3d12.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HeapDescription
    {
        public ulong SizeInBytes;
        public Shims.D3D12X.Binding.HeapProperties Properties;
        public ulong Alignment;
        public int Flags;
    }

    /// <summary>D3D12_TILED_RESOURCE_COORDINATE (d3d12.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TileCoordinate
    {
        public uint X;
        public uint Y;
        public uint Z;
        public uint Subresource;
    }

    /// <summary>D3D12_TILE_REGION_SIZE (d3d12.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TileRegion
    {
        public uint NumTiles;
        public int UseBox;
        public uint Width;
        public ushort Height;
        public ushort Depth;
    }
}
