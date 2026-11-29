// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.D3D12X.Resources;
using FiveStar.Loader.Shims.Xg;
using FiveStar.Loader.Tests.Support;
using Vortice.Direct3D12;
using Xunit;
using ResourceDescription = FiveStar.Loader.Shims.D3D12X.ResourceDescription;

namespace FiveStar.Loader.Tests;

/// <summary>The GPU detile of a CPU-mapped texture straight from memory (GpuDetiles) against the CPU's (XgCopier).</summary>
public sealed unsafe class GpuDetileTests
{
    private const int R8Unorm = 61;
    private const int Rg8Unorm = 49;
    private const int Rgba8Unorm = 28;
    private const int Texture2D = 3;
    private const int RowMajorLayout = 0x100;
    private const ulong Address = 0x7000_0000;
    private const int WaitMilliseconds = 10_000;

    /// <summary>
    /// A 1080p video plane (R8, 64 KB blocks), a plane whose rows end inside a dword (4 KB blocks), a 2-byte RG8 plane
    /// (a video's chroma at half size), RGBA8 and a linear
    /// layout: the texture read back holds what the CPU detile gives. The bytes come in two runs from two buffers, as
    /// pages from two sections do.
    /// </summary>
    [Theory]
    [InlineData(1920, 1080, R8Unorm, 1, false)]
    [InlineData(301, 77, R8Unorm, 1, false)]
    [InlineData(960, 540, Rg8Unorm, 2, false)]
    [InlineData(64, 64, Rgba8Unorm, 4, false)]
    [InlineData(100, 50, Rgba8Unorm, 4, true)]
    public void A_texture_detiled_on_the_gpu_holds_what_the_cpu_detile_gives(int width, int height, int format, int elementBytes, bool linear)
    {
        using var test = TestRuntime.Create();
        _ = new XboxDevice(test);
        nint device12 = test.Runtime.D3D12X.Objects.DesktopDevice;
        System.Runtime.InteropServices.Marshal.AddRef(device12);
        using var device = new ID3D12Device(device12);

        var texture = Texture(device, width, height, format, elementBytes, linear, out var desktop);
        Assert.True(GpuDetileShape.TryOf(texture, out var shape));

        byte[] tiled = new byte[texture.Size];
        new Random(width * height).NextBytes(tiled);
        ulong split = Split(shape.MipBytes);
        using var first = Upload(device, tiled, shape.MipStart, split);
        using var second = Upload(device, tiled, shape.MipStart + split, shape.MipBytes - split);
        var runs = new List<DetileRun> { new(first.NativePointer, 0, 0, split), new(second.NativePointer, 0, split, shape.MipBytes - split) };

        Assert.True(test.Runtime.D3D12X.Textures.Uploader.UploadDetiled(device12, texture, runs, shape), test.Runtime.D3D12X.Textures.Uploader.Failure);
        byte[] expected = new byte[width * height * elementBytes];

        fixed (byte* linearBytes = expected, source = tiled)
        {
            uint pitch = (uint)(width * elementBytes);
            Assert.Equal(0, XgCopier.From(texture.Layout, linearBytes, 0, 0, source, pitch, pitch * (uint)height));
        }

        Assert.Equal(expected, ReadBack(device, desktop, test.Runtime.D3D12X.Textures.Uploader, width * elementBytes, height));
        desktop.Dispose();
    }

    /// <summary>Where the second run starts: a page boundary past the middle, or the middle's dword for a small texture.</summary>
    private static ulong Split(ulong bytes)
    {
        ulong half = (bytes / 2) & ~3UL;

        if (bytes > GpuTexture.PageBytes * 2)
        {
            half &= ~(GpuTexture.PageBytes - 1);
        }

        return half;
    }

    private static GpuTexture Texture(ID3D12Device device, int width, int height, int format, int elementBytes, bool linear, out ID3D12Resource desktop)
    {
        var description = new ResourceDescription { Dimension = Texture2D, Width = (ulong)width, Height = (uint)height, DepthOrArraySize = 1, MipLevels = 1, Format = format, SampleCount = 1 };
        description.Layout = (int)(XgSwizzleModes.ModeBase | XgSwizzleModes.Suggest((long)width * height * elementBytes));

        if (linear)
        {
            description.Layout = RowMajorLayout;
        }

        XgLayoutBuilder.Build(GpuTextures.ToXg(&description), out var layout);
        var desktopDescription = Vortice.Direct3D12.ResourceDescription.Texture2D((Vortice.DXGI.Format)format, (uint)width, (uint)height, 1, 1);
        desktop = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None, desktopDescription, ResourceStates.Common);

        return new GpuTexture(Address, description, desktop.NativePointer, format, 0, false, layout);
    }

    private static ID3D12Resource Upload(ID3D12Device device, byte[] bytes, ulong start, ulong length)
    {
        var buffer = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(length), ResourceStates.GenericRead);
        void* data;
        buffer.Map(0, null, &data).CheckError();
        bytes.AsSpan((int)start, (int)length).CopyTo(new Span<byte>(data, (int)length));
        buffer.Unmap(0);

        return buffer;
    }

    /// <summary>The texture's rows, read back on a queue of the test's own after the uploader's work (OrderBefore).</summary>
    private static byte[] ReadBack(ID3D12Device device, ID3D12Resource texture, GpuTextureUploader uploader, int rowBytes, int rows)
    {
        var footprints = new PlacedSubresourceFootPrint[1];
        device.GetCopyableFootprints(texture.Description, 0, 1, 0, footprints, new uint[1], new ulong[1], out ulong total);
        using var readback = device.CreateCommittedResource(new HeapProperties(HeapType.Readback), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(total), ResourceStates.CopyDest);
        using var queue = device.CreateCommandQueue(new Vortice.Direct3D12.CommandQueueDescription(CommandListType.Direct));
        using var allocator = device.CreateCommandAllocator(CommandListType.Direct);
        using var list = device.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, allocator, null);

        list.CopyTextureRegion(new TextureCopyLocation(readback, footprints[0]), 0, 0, 0, new TextureCopyLocation(texture, 0), null);
        list.Close();
        uploader.OrderBefore(queue.NativePointer);
        queue.ExecuteCommandList(list);
        using var fence = device.CreateFence(0);
        queue.Signal(fence, 1).CheckError();

        var waited = System.Diagnostics.Stopwatch.StartNew();

        while (fence.CompletedValue < 1 && waited.ElapsedMilliseconds < WaitMilliseconds)
        {
            Thread.Sleep(1);
        }

        return Rows(readback, (int)footprints[0].Footprint.RowPitch, rowBytes, rows);
    }

    private static byte[] Rows(ID3D12Resource readback, int pitch, int rowBytes, int rows)
    {
        var bytes = new byte[rowBytes * rows];
        void* data;
        readback.Map(0, null, &data).CheckError();

        for (int row = 0; row < rows; row++)
        {
            new ReadOnlySpan<byte>((byte*)data + ((long)row * pitch), rowBytes).CopyTo(bytes.AsSpan(row * rowBytes, rowBytes));
        }

        readback.Unmap(0);

        return bytes;
    }
}
