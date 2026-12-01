// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Runtime.InteropServices;
using FiveStar.Graphics;
using FiveStar.Graphics.Rendering;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims;
using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Binding;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// A probe of the machine's adapter, run only with FIVESTAR_TILE_PROBE=&lt;result file&gt; and one case a process
/// (FIVESTAR_TILE_PROBE_CASE; FIVESTAR_TILE_PROBE_DEBUG=1 for the debug layer): whether a reserved buffer's 64 KiB
/// tiles can sit on a heap opened in place over game memory beside tiles on a default heap, whether the CPU reaches
/// tiles on a GPU upload heap through a placed buffer on the same heap, and how large a reserved buffer may be. Every
/// step is appended to the file as it is done. The measurements it follows are UlisesVoxer's in VIctory issue 3703
/// (comment 7264465705), which left these cases untested.
/// </summary>
[Collection(nameof(GpuUploadHeapsTests))]
public sealed unsafe class TiledResidencyProbeTests
{
    private const ulong Tile = 0x10000;
    private const uint Marker = 0x51ECE5;
    private const uint Written = 0xC0FFEE;

    /// <summary>ID3D12Device::CreateHeap, CreateReservedResource; ID3D12Device3::OpenExistingHeapFromAddress; ID3D12CommandQueue::UpdateTileMappings (d3d12.h).</summary>
    private const int CreateHeapSlot = 28;
    private const int CreateReservedResourceSlot = 30;
    private const int OpenHeapFromAddressSlot = 48;
    private const int UpdateTileMappingsSlot = 8;

    private const int OnlyBuffers = 0xC0;
    private const int UnorderedAccess = 0x4;
    private const int RowMajor = 1;
    private const int CopyDest = 0x400;
    private const int GenericRead = 0xAC3;
    private const int DefaultHeap = 1;
    private const int ReadbackHeap = 3;

    private static readonly Guid HeapIid = new("6b3b2502-6e51-45b3-90ee-9884265e8df3");
    private static readonly Guid ResourceIid = new("696442be-a72e-4059-bc79-5b5c98040fad");
    private static readonly Guid Device3Iid = new("81dadc15-2bad-4392-93c5-101345c4aa98");

    private static string path = string.Empty;

    [Fact]
    public void Probe_the_adapter()
    {
        string? file = Environment.GetEnvironmentVariable("FIVESTAR_TILE_PROBE");
        string name = Environment.GetEnvironmentVariable("FIVESTAR_TILE_PROBE_CASE") ?? string.Empty;
        bool debugLayer = Environment.GetEnvironmentVariable("FIVESTAR_TILE_PROBE_DEBUG") == "1";

        if (string.IsNullOrEmpty(file))
        {
            return;
        }

        path = file;
        using var gpu = new GpuDevice(0, debugLayer);
        Step($"== case {name}, debug layer {debugLayer}, {gpu.AdapterName}");

        try
        {
            Case(name, gpu);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or SharpGen.Runtime.SharpGenException)
        {
            Step($"{exception.GetType().Name}: {exception.Message.Trim()}");
        }

        Step($"device removed: {gpu.Removed}; errors: {string.Join(" | ", gpu.TakeErrors())}");
    }

    private static void Case(string name, GpuDevice gpu)
    {
        nint device = gpu.Device.NativePointer;

        if (name == "default")
        {
            DefaultTiles(gpu, device);
        }
        else if (name == "section")
        {
            InPlace(gpu, device, true);
        }
        else if (name == "commit")
        {
            InPlace(gpu, device, false);
        }
        else if (name == "upload")
        {
            UploadHeapBehindTiles(gpu, device);
        }
        else
        {
            Sizes(device);
        }
    }

    private static void Step(string text)
    {
        File.AppendAllText(path, text + "\n");
    }

    /// <summary>The known-good case: four tiles on a default heap, written and read back.</summary>
    private static void DefaultTiles(GpuDevice gpu, nint device)
    {
        nint card = Heap(device, DefaultHeap, 4 * Tile);
        nint reserved = Reserved(device, 4 * Tile);
        using var context = new CommandContext(gpu.Device);
        MapTiles(context, reserved, 0, 4, card, 0);
        Write(context, device, reserved, (2 * Tile) + 8, Written);
        Step(Hex("default-heap tile read back", ReadBack(context, device, reserved, (2 * Tile) + 8), Written));
    }

    /// <summary>Tiles 0 and 1 on a heap opened in place (over a page section as the page store's, or over committed memory), tiles 2 and 3 on a default heap.</summary>
    private static void InPlace(GpuDevice gpu, nint device, bool section)
    {
        var log = new LoaderLog(TextWriter.Null, null, false);
        using var memory = new XMemPhysicalMemory(log);
        nint views;
        nint inPlace;
        uint heapTile = 0;

        if (section)
        {
            inPlace = SectionHeap(memory, new SectionHeaps(log), device, out views, out heapTile);
        }
        else
        {
            views = Kernel32.VirtualAlloc(0, (nuint)(2 * Tile), Win32Constants.MemReserve | Win32Constants.MemCommit, Win32Constants.PageReadWrite);
            inPlace = OpenInPlace(device, views);
        }

        Step($"heap opened in place: 0x{inPlace:x} (its tile {heapTile}), memory at 0x{views:x}");
        nint card = Heap(device, DefaultHeap, 2 * Tile);
        nint reserved = Reserved(device, 4 * Tile);

        if (inPlace == 0 || card == 0 || reserved == 0)
        {
            return;
        }

        using var context = new CommandContext(gpu.Device);
        MapTiles(context, reserved, 2, 2, card, 0);
        MapTiles(context, reserved, 0, 2, inPlace, heapTile);

        *(uint*)(views + 16) = Marker;
        Step(Hex("the GPU read through the in-place tile what the CPU wrote", ReadBack(context, device, reserved, 16), Marker));
        Write(context, device, reserved, Tile + 32, Written);
        Step(Hex("the CPU read after a GPU copy into the next in-place tile", *(uint*)(views + (nint)Tile + 32), Written));
        Write(context, device, reserved, (2 * Tile) + 8, Written);
        Step(Hex("default-heap tile of the same buffer read back", ReadBack(context, device, reserved, (2 * Tile) + 8), Written));
    }

    /// <summary>Two consecutive pages of a page section, mapped at <paramref name="views"/>, and the heap opened over their section.</summary>
    private static nint SectionHeap(XMemPhysicalMemory memory, SectionHeaps sections, nint device, out nint views, out uint heapTile)
    {
        ulong* frames = stackalloc ulong[2];
        ulong count = 2;
        _ = memory.AllocatePages(0x380, &count, frames);
        views = memory.VirtualAlloc(0, (nuint)(2 * Tile), 0x20402000, 0x21, 0x4);
        _ = memory.MapPages(views, 2, frames);
        _ = memory.TryLocate(views, out var chunk, out ulong offset);

        _ = memory.TryLocate(views + (nint)Tile, out var second, out ulong secondOffset);
        Step($"pages consecutive in one section: {ReferenceEquals(chunk, second) && secondOffset == offset + Tile}");
        nint heap = sections.Heap(device, chunk!, offset, SectionHeapUse.Placed, out ulong inHeap, out _);
        heapTile = (uint)(inHeap / Tile);

        return heap;
    }

    private static nint OpenInPlace(nint device, nint address)
    {
        Guid device3Iid = Device3Iid;
        nint device3 = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)ComObject.Slot(device, ComObject.QueryInterfaceSlot))(device, &device3Iid, &device3);

        if (HResult.Failed(hr))
        {
            Step($"QueryInterface(ID3D12Device3): {HResult.Format(hr)}");

            return 0;
        }

        Guid heapIid = HeapIid;
        nint heap = 0;
        hr = ((delegate* unmanaged<nint, nint, Guid*, nint*, int>)ComObject.Slot(device3, OpenHeapFromAddressSlot))(device3, address, &heapIid, &heap);
        Step($"OpenExistingHeapFromAddress: {HResult.Format(hr)}");

        return heap;
    }

    /// <summary>Four tiles on a GPU upload heap that a placed buffer also covers: the CPU writes and reads through the placed buffer's mapping.</summary>
    private static void UploadHeapBehindTiles(GpuDevice gpu, nint device)
    {
        const ulong heapTiles = 16;
        const uint firstHeapTile = 4;

        Step($"GPU upload heaps supported: {GpuUploadHeaps.Supported(device)}");
        nint heap = Heap(device, GpuUploadHeaps.GpuUpload, heapTiles * Tile);
        nint placed = heap == 0 ? 0 : DesktopCalls.CreatePlacedBuffer(device, heap, 0, heapTiles * Tile, UnorderedAccess, 0);
        byte* mapped = placed == 0 ? null : DesktopCalls.Map(placed);
        nint reserved = Reserved(device, 4 * Tile);
        Step($"placed buffer over the heap 0x{placed:x}, mapped at 0x{(nint)mapped:x}");

        if (mapped == null || reserved == 0)
        {
            return;
        }

        using var context = new CommandContext(gpu.Device);
        MapTiles(context, reserved, 0, 4, heap, firstHeapTile);

        *(uint*)(mapped + (firstHeapTile * Tile) + 16) = Marker;
        Step(Hex("the GPU read through the reserved buffer what the CPU wrote through the placed buffer's mapping", ReadBack(context, device, reserved, 16), Marker));
        Write(context, device, reserved, Tile + 32, Written);
        Step(Hex("the CPU read through the mapping after a GPU copy into the reserved buffer", *(uint*)(mapped + ((firstHeapTile + 1) * Tile) + 32), Written));
    }

    private static void Sizes(nint device)
    {
        foreach (ulong bytes in new[] { 0x65120000UL, 0x185c00000UL, 0x600000000UL, 0x4000000000UL })
        {
            ComObject.Release(Reserved(device, bytes));
        }
    }

    private static string Hex(string what, uint value, uint expected)
    {
        string verdict = value == expected ? "ok" : "WRONG";

        return string.Create(CultureInfo.InvariantCulture, $"{what}: 0x{value:x} (expected 0x{expected:x}: {verdict})");
    }

    /// <summary>A heap of <paramref name="bytes"/> for buffers, of the given type; 0 when refused.</summary>
    private static nint Heap(nint device, int type, ulong bytes)
    {
        var description = new HeapDescription { SizeInBytes = bytes, Properties = new HeapProperties { Type = type, CreationNodeMask = 1, VisibleNodeMask = 1 }, Alignment = Tile, Flags = OnlyBuffers };
        Guid iid = HeapIid;
        nint heap = 0;
        int hr = ((delegate* unmanaged<nint, HeapDescription*, Guid*, nint*, int>)ComObject.Slot(device, CreateHeapSlot))(device, &description, &iid, &heap);
        Step($"CreateHeap(type {type}, {bytes / Tile} tiles): {HResult.Format(hr)}");

        return heap;
    }

    /// <summary>A reserved buffer of <paramref name="bytes"/> with unordered access, in the common state; 0 when refused.</summary>
    private static nint Reserved(nint device, ulong bytes)
    {
        var description = new ResourceDescription { Dimension = ResourceDescription.BufferDimension, Width = bytes, Height = 1, DepthOrArraySize = 1, MipLevels = 1, SampleCount = 1, Layout = RowMajor, Flags = UnorderedAccess };
        Guid iid = ResourceIid;
        nint resource = 0;
        int hr = ((delegate* unmanaged<nint, ResourceDescription*, int, void*, Guid*, nint*, int>)ComObject.Slot(device, CreateReservedResourceSlot))(device, &description, 0, null, &iid, &resource);
        Step($"CreateReservedResource({bytes >> 20} MiB buffer): {HResult.Format(hr)}");

        return resource;
    }

    /// <summary>Maps <paramref name="tiles"/> tiles of <paramref name="resource"/> from <paramref name="first"/> to <paramref name="heap"/>'s tiles from <paramref name="heapTile"/>, in one call, and waits for the queue.</summary>
    private static void MapTiles(CommandContext context, nint resource, uint first, uint tiles, nint heap, uint heapTile)
    {
        var start = new TileCoordinate { X = first };
        var size = new TileRegion { NumTiles = tiles };
        int flags = 0;
        uint count = tiles;
        nint queue = context.Queue.NativePointer;
        ((delegate* unmanaged<nint, nint, uint, TileCoordinate*, TileRegion*, nint, uint, int*, uint*, uint*, int, void>)ComObject.Slot(queue, UpdateTileMappingsSlot))(queue, resource, 1, &start, &size, heap, 1, &flags, &heapTile, &count, 0);

        Step($"UpdateTileMappings(tiles {first}..{first + tiles - 1} to heap 0x{heap:x} tile {heapTile}) called");
        context.ExecuteAndWait();
        Step("  the queue ran past it");
    }

    /// <summary>The dword at <paramref name="offset"/> of <paramref name="resource"/>, copied out by the GPU.</summary>
    private static uint ReadBack(CommandContext context, nint device, nint resource, ulong offset)
    {
        nint readback = DesktopCalls.CreateBuffer(device, new HeapProperties { Type = ReadbackHeap }, Tile, 0, CopyDest);
        Step($"  readback buffer 0x{readback:x}");
        context.List.CopyBufferRegion(new Vortice.Direct3D12.ID3D12Resource(readback), 0, new Vortice.Direct3D12.ID3D12Resource(resource), offset, sizeof(uint));
        context.ExecuteAndWait();

        return *(uint*)DesktopCalls.Map(readback);
    }

    /// <summary>Copies <paramref name="value"/> to <paramref name="offset"/> of <paramref name="resource"/> on the GPU, from an upload buffer.</summary>
    private static void Write(CommandContext context, nint device, nint resource, ulong offset, uint value)
    {
        nint upload = DesktopCalls.CreateBuffer(device, new HeapProperties { Type = HeapProperties.Upload }, Tile, 0, GenericRead);
        Step($"  upload buffer 0x{upload:x}");
        *(uint*)DesktopCalls.Map(upload) = value;
        context.List.CopyBufferRegion(new Vortice.Direct3D12.ID3D12Resource(resource), offset, new Vortice.Direct3D12.ID3D12Resource(upload), 0, sizeof(uint));
        context.ExecuteAndWait();
    }

    /// <summary>D3D12_HEAP_DESC (d3d12.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HeapDescription
    {
        public ulong SizeInBytes;
        public HeapProperties Properties;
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
