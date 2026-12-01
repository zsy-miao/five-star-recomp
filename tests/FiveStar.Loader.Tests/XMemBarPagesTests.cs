// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Graphics;
using FiveStar.Graphics.Rendering;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims;
using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Loader.Tests.Support;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// <c>--bar-pool-pieces</c>: a write-combined piece of a game placeholder lives in a GPU upload heap at its address.
/// The page logic runs over a stand-in heap (plain memory at the piece's address); the heap itself on WARP and, with
/// FIVESTAR_BAR_HARDWARE=1, on the machine's adapter.
/// </summary>
[Collection(nameof(GpuUploadHeapsTests))]
public sealed unsafe class XMemBarPagesTests
{
    private const ulong Page = 0x10000;
    private const ulong PieceBytes = 0x2f00000;
    private const ulong PlaceholderBytes = 0x4000000;
    private const uint PieceType = 0x20406000;
    private const ulong PieceFlags = 0x27;
    private const uint WriteCombinedGraphics = 0x2404;
    private const uint WriteCombinedReadOnly = 0x8404;
    private const uint CachedGraphics = 0x2004;
    private const uint Reserve64K = 0x20402000;
    private const uint Marker = 0x51ECE5;
    private const uint Written = 0xC0FFEE;
    private const int CopyDest = 0x400;
    private const int CrossAdapterAndUnordered = 0x14;

    [Fact]
    public void A_piece_holds_its_frames_bytes_and_gives_them_back_when_unmapped_remapped_or_mapped_elsewhere()
    {
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        nint piece = Piece(memory, StandIn);

        try
        {
            ulong* frames = stackalloc ulong[2];
            ulong count = 2;
            Assert.Equal(1, memory.AllocatePages(0x280, &count, frames));

            // Bytes the frame had before its first mapping are copied in; a page-list write reaches the heap.
            Assert.True(memory.WriteFrames(frames, 0, BitConverter.GetBytes(Marker)));
            Assert.Equal(piece, memory.MapPages(piece, 1, frames));
            Assert.Equal(Marker, *(uint*)piece);
            Assert.True(memory.TryLocate(piece, out var chunk, out ulong offset));
            Assert.NotEqual(0, chunk.Heap);
            Assert.Equal(0UL, offset);

            *(uint*)(piece + 4) = Written;
            Assert.True(memory.WriteFrames(frames, 8, BitConverter.GetBytes(Marker)));
            Assert.Equal(Marker, *(uint*)(piece + 8));

            // Remapped: the first frame's bytes go back to its section, where a view elsewhere sees them.
            Assert.Equal(piece, memory.MapPages(piece, 1, frames + 1));
            nint other = memory.VirtualAlloc(0, (nuint)Page, Reserve64K, 0x21, 0x4);
            Assert.Equal(other, memory.MapPages(other, 1, frames));
            Assert.Equal(Written, *(uint*)(other + 4));
            Assert.Equal(Marker, *(uint*)(other + 8));
            Assert.Equal(0L, memory.BarPages.Diverged);

            // Unmapped: the page reads as unmapped and the second frame is no longer bound.
            Assert.Equal(piece, memory.MapPages(piece, 1, null));
            Assert.False(memory.TryLocate(piece, out _, out _));
            Assert.Equal(0, memory.BarPages.Bound);
            Assert.Equal(2L, memory.BarPages.CopiedBack);
        }
        finally
        {
            Release(piece);
        }
    }

    [Fact]
    public void A_bound_frame_mapped_a_second_time_is_counted_and_a_freed_one_is_unbound()
    {
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        nint piece = Piece(memory, StandIn);

        try
        {
            ulong frame;
            ulong count = 1;
            Assert.Equal(1, memory.AllocatePages(0x280, &count, &frame));
            Assert.Equal(piece, memory.MapPages(piece, 1, &frame));
            *(uint*)piece = Written;

            nint other = memory.VirtualAlloc(0, (nuint)Page, Reserve64K, 0x21, 0x4);
            Assert.Equal(other, memory.MapPages(other, 1, &frame));
            Assert.Equal(Written, *(uint*)other);
            Assert.Equal(1L, memory.BarPages.Diverged);

            Assert.Equal(1, memory.FreePages(1, &frame));
            Assert.Equal(0, memory.BarPages.Bound);
        }
        finally
        {
            Release(piece);
        }
    }

    [Fact]
    public void A_piece_without_a_heap_at_its_address_stays_a_placeholder_of_views()
    {
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        nint piece = Piece(memory, (_, _) => (0, 0));

        ulong frame;
        ulong count = 1;
        Assert.Equal(1, memory.AllocatePages(0x280, &count, &frame));
        Assert.Equal(piece, memory.MapPages(piece, 1, &frame));
        *(uint*)piece = Marker;

        Assert.True(memory.TryLocate(piece, out var chunk, out ulong offset));
        Assert.Equal(0, chunk.Heap);
        Assert.Equal(Marker, *(uint*)(chunk.Window + (nint)offset));
    }

    [Fact]
    public void A_cached_gpu_read_write_piece_goes_to_video_memory_and_a_gpu_read_only_one_stays()
    {
        const ulong bytes = 0x2000000;
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));

        XMemBarPages.Enabled = true;
        memory.BarPages.Heaps = StandIn;
        nint placeholder = 0;

        try
        {
            placeholder = memory.VirtualAlloc(0, (nuint)PlaceholderBytes, Win32Constants.MemReserve | MemoryConstants.MemReservePlaceholder, 0x7, Win32Constants.PageNoAccess);
            Assert.NotEqual(0, Kernel32.VirtualFree(placeholder, (nuint)bytes, Win32Constants.MemRelease | MemoryConstants.MemPreservePlaceholder));
            // The rest of the placeholder is the second piece already.
            Assert.Equal(placeholder, memory.VirtualAlloc(placeholder, (nuint)bytes, PieceType, PieceFlags, CachedGraphics));
            Assert.Equal(placeholder + (nint)bytes, memory.VirtualAlloc(placeholder + (nint)bytes, (nuint)bytes, PieceType, PieceFlags, WriteCombinedReadOnly));

            ulong* frames = stackalloc ulong[2];
            ulong count = 2;
            Assert.Equal(1, memory.AllocatePages(0x280, &count, frames));
            Assert.Equal(placeholder, memory.MapPages(placeholder, 1, frames));
            Assert.Equal(placeholder + (nint)bytes, memory.MapPages(placeholder + (nint)bytes, 1, frames + 1));

            Assert.True(memory.TryLocate(placeholder, out var cached, out _));
            Assert.True(memory.TryLocate(placeholder + (nint)bytes, out var readOnly, out _));
            Assert.NotEqual(0, cached.Heap);
            Assert.Equal(0, readOnly.Heap);
        }
        finally
        {
            XMemBarPages.Enabled = false;
            Release(placeholder);
        }
    }

    [WarpFact]
    public void On_warp_a_page_written_through_the_heap_is_read_by_a_gpu_copy_and_no_room_keeps_system_memory()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);
        HeapRoundTrip(gpu.Device, PieceBytes);
    }

    /// <summary>The same on the machine's own adapter, only with FIVESTAR_BAR_HARDWARE=1.</summary>
    [Fact]
    public void On_the_hardware_adapter_a_page_written_through_the_heap_is_read_by_a_gpu_copy()
    {
        if (Environment.GetEnvironmentVariable("FIVESTAR_BAR_HARDWARE") != "1")
        {
            return;
        }

        Vortice.Direct3D12.D3D12.D3D12CreateDevice((Vortice.DXGI.IDXGIAdapter?)null, Vortice.Direct3D.FeatureLevel.Level_12_1, out Vortice.Direct3D12.ID3D12Device? hardware).CheckError();

        using (hardware)
        {
            HeapRoundTrip(hardware!, PieceBytes);
        }
    }

    private static (nint Mapped, nint Heap) StandIn(nint address, ulong bytes)
    {
        nint made = Kernel32.VirtualAlloc(address, (nuint)bytes, Win32Constants.MemReserve | Win32Constants.MemCommit, Win32Constants.PageReadWrite);

        return (made, 1);
    }

    /// <summary>A game placeholder with its first <see cref="PieceBytes"/> split off and reserved as a write-combined piece.</summary>
    private static nint Piece(XMemPhysicalMemory memory, Func<nint, ulong, (nint Mapped, nint Heap)> heaps)
    {
        XMemBarPages.Enabled = true;
        memory.BarPages.Heaps = heaps;

        try
        {
            nint placeholder = memory.VirtualAlloc(0, (nuint)PlaceholderBytes, Win32Constants.MemReserve | MemoryConstants.MemReservePlaceholder, 0x7, Win32Constants.PageNoAccess);
            Assert.NotEqual(0, Kernel32.VirtualFree(placeholder, (nuint)PieceBytes, Win32Constants.MemRelease | MemoryConstants.MemPreservePlaceholder));
            Assert.Equal(placeholder, memory.VirtualAlloc(placeholder, (nuint)PieceBytes, PieceType, PieceFlags, WriteCombinedGraphics));

            return placeholder;
        }
        finally
        {
            XMemBarPages.Enabled = false;
        }
    }

    private static void Release(nint piece)
    {
        _ = Kernel32.VirtualFree(piece, 0, Win32Constants.MemRelease);
    }

    /// <summary>A heap at a freed address on <paramref name="device"/>; a marker written by the CPU is copied out by the GPU through a buffer placed with the piece's flags.</summary>
    private static void HeapRoundTrip(Vortice.Direct3D12.ID3D12Device device, ulong bytes)
    {
        var heaps = new BarHeapMemory(() => device.NativePointer, new LoaderLog(TextWriter.Null, null, false)) { Room = _ => false };
        nint hole = Kernel32.VirtualAlloc(0, (nuint)bytes, Win32Constants.MemReserve, Win32Constants.PageNoAccess);
        Assert.NotEqual(0, Kernel32.VirtualFree(hole, 0, Win32Constants.MemRelease));

        // No room in the local budget: no heap, the piece stays system memory.
        Assert.Equal((0, 0), heaps.AllocateAt(hole, bytes));

        heaps.Room = _ => true;
        var (mapped, heap) = heaps.AllocateAt(hole, bytes);

        // No GPU upload heaps on this device, or its mapping did not land at the hole.
        if (mapped == 0)
        {
            return;
        }

        Assert.Equal(hole, mapped);
        *(uint*)(mapped + (nint)Page) = Marker;

        var chunk = new XMemPageChunk(heap, mapped, 0, bytes / Page, heap);
        nint dev = device.NativePointer;
        nint placed = DesktopCalls.CreatePlacedBuffer(dev, heap, Page, Page, SectionHeaps.BufferFlags(chunk, CrossAdapterAndUnordered), 0);
        nint readback = DesktopCalls.CreateBuffer(dev, new HeapProperties { Type = 3 }, Page, 0, CopyDest);
        Assert.NotEqual(0, placed);

        using var context = new CommandContext(device);
        context.List.CopyBufferRegion(new Vortice.Direct3D12.ID3D12Resource(readback), 0, new Vortice.Direct3D12.ID3D12Resource(placed), 0, sizeof(uint));
        context.ExecuteAndWait();

        Assert.Equal(Marker, *(uint*)DesktopCalls.Map(readback));
    }
}
