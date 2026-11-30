// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Graphics;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Loader.Tests.Support;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// <c>--bar-graphics-memory</c> with its probe on WARP: a copy recorded into the heap is counted, and the probe
/// runs it first on its own queue, so its bytes are there through the CPU mapping before the game's list runs.
/// </summary>
[Collection(nameof(GpuUploadHeapsTests))]
public sealed unsafe class BarHeapMemoryTests
{
    private const int GenericRead = 0xAC3;
    private const uint Marker = 0x12345678;
    private const ulong Offset = 0x100;
    private const nuint GameHeapBytes = 0x89700000;

    [WarpFact]
    public void A_copy_into_a_gpu_upload_heap_is_counted_and_run_first_by_the_probe()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);
        Probe(gpu.Device.NativePointer, (nuint)BarHeapMemory.MinimumBytes);
    }

    /// <summary>
    /// The same on the machine's own adapter with the game's heap size, only with FIVESTAR_BAR_HARDWARE=1: a heap made not
    /// resident (WARP ignores residency) loses the device at this write (docs/physical-memory.md).
    /// </summary>
    [Fact]
    public void On_the_hardware_adapter_the_probe_write_lands_in_a_heap_of_the_games_size()
    {
        if (Environment.GetEnvironmentVariable("FIVESTAR_BAR_HARDWARE") != "1")
        {
            return;
        }

        Vortice.Direct3D12.D3D12.D3D12CreateDevice((Vortice.DXGI.IDXGIAdapter?)null, Vortice.Direct3D.FeatureLevel.Level_12_1, out Vortice.Direct3D12.ID3D12Device? hardware).CheckError();

        using (hardware)
        {
            Probe(hardware!.NativePointer, GameHeapBytes);
        }
    }

    /// <summary>
    /// The game's first allocations through the xmem shims of a whole runtime, with FIVESTAR_BAR_HARDWARE=1: the two
    /// 24 GiB reservations, the coherent heap, then the write-combined graphics heap, which the runtime makes a GPU
    /// upload heap on its early device; the probe's write at the heap's creation must land.
    /// </summary>
    [Fact]
    public void In_a_runtime_the_probe_write_lands_after_the_games_first_allocations()
    {
        if (Environment.GetEnvironmentVariable("FIVESTAR_BAR_HARDWARE") != "1")
        {
            return;
        }

        const uint Reserve64K = 0x20402000;
        const uint CommitLarge = 0x20003000;
        nuint streaming = unchecked((nuint)0x600000000UL);
        const nuint Coherent = 0x49400000;

        try
        {
            BarHeapMemory.Enabled = true;
            BarHeapProbe.Enabled = true;

            var text = new StringWriter();
            using var test = TestRuntime.Create(log: text);
            var virtualAlloc = (delegate* unmanaged<nint, nuint, uint, ulong, uint, nint>)test.Shim("xmem.dll", "XMemVirtualAlloc");
            long failed = BarHeapProbe.Failed;
            long passed = BarHeapProbe.Passed;

            Assert.NotEqual(0, virtualAlloc(0, streaming, Reserve64K, 0x21, 0x4));
            Assert.NotEqual(0, virtualAlloc(0, streaming, Reserve64K, 0x3, 0x801));
            Assert.NotEqual(0, virtualAlloc(0, Coherent, CommitLarge, 0x183, 0x22004));
            nint heap = virtualAlloc(0, GameHeapBytes, CommitLarge, 0x283, 0x2404);

            Assert.NotEqual(0, heap);
            Assert.True(BarHeapMemory.Contains(heap, 1), "the graphics heap is no GPU upload heap here: " + text);
            Assert.True(failed == BarHeapProbe.Failed, text.ToString());
            Assert.True(BarHeapProbe.Passed > passed);
        }
        finally
        {
            BarHeapMemory.Enabled = false;
            BarHeapProbe.Enabled = false;
        }
    }

    [Theory]
    [InlineData(0, false, true, true, "no device")]
    [InlineData(1, true, true, true, "memory homes: the adapter has unified memory")]
    [InlineData(1, false, false, true, "the device has no GPU upload heaps")]
    [InlineData(1, false, true, false, "does not fit the GPU's local budget")]
    public void Without_a_device_on_unified_memory_or_without_gpu_upload_heaps_or_room_the_graphics_heap_stays_system_memory_and_says_why(int device, bool unified, bool supports, bool room, string why)
    {
        var text = new StringWriter();
        var heaps = new BarHeapMemory(() => device, new LoaderLog(text, null, false)) { Unified = _ => unified, Supports = _ => supports, Room = _ => room };

        Assert.Equal(0, heaps.Allocate(GameHeapBytes));
        Assert.Contains(why, text.ToString(), StringComparison.Ordinal);
    }

    /// <summary>The architecture query answers on WARP; with FIVESTAR_BAR_HARDWARE=1 the machine's discrete adapter is not unified memory.</summary>
    [WarpFact]
    public void The_architecture_query_answers_and_a_discrete_adapter_is_not_unified_memory()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);
        _ = AdapterMemory.Unified(gpu.Device.NativePointer);

        if (Environment.GetEnvironmentVariable("FIVESTAR_BAR_HARDWARE") != "1")
        {
            return;
        }

        Vortice.Direct3D12.D3D12.D3D12CreateDevice((Vortice.DXGI.IDXGIAdapter?)null, Vortice.Direct3D.FeatureLevel.Level_12_1, out Vortice.Direct3D12.ID3D12Device? hardware).CheckError();

        using (hardware)
        {
            Assert.False(AdapterMemory.Unified(hardware!.NativePointer));
        }
    }

    [WarpFact]
    public void A_heap_that_cannot_be_mapped_at_the_address_is_dropped_and_logged()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);
        Elsewhere(gpu.Device.NativePointer);
    }

    /// <summary>The same on the machine's own adapter, only with FIVESTAR_BAR_HARDWARE=1.</summary>
    [Fact]
    public void On_the_hardware_adapter_a_heap_that_cannot_be_mapped_at_the_address_is_dropped_and_logged()
    {
        if (Environment.GetEnvironmentVariable("FIVESTAR_BAR_HARDWARE") != "1")
        {
            return;
        }

        Vortice.Direct3D12.D3D12.D3D12CreateDevice((Vortice.DXGI.IDXGIAdapter?)null, Vortice.Direct3D.FeatureLevel.Level_12_1, out Vortice.Direct3D12.ID3D12Device? hardware).CheckError();

        using (hardware)
        {
            Elsewhere(hardware!.NativePointer);
        }
    }

    /// <summary>An address the test holds itself: the driver's mapping cannot land there.</summary>
    private static void Elsewhere(nint device)
    {
        var text = new StringWriter();
        ulong bytes = BarHeapMemory.MinimumBytes;
        nint held = Native.Kernel32.VirtualAlloc(0, (nuint)bytes, Native.Win32Constants.MemReserve, Native.Win32Constants.PageNoAccess);
        var heaps = new BarHeapMemory(() => device, new LoaderLog(text, null, false)) { Unified = _ => false, Room = _ => true, Place = _ => held };

        try
        {
            if (!heaps.Supports(device))
            {
                return;
            }

            // The mapping lands elsewhere, or the driver finds no room with the rest held: either way a warning.
            Assert.Equal(0, heaps.Allocate((nuint)bytes));
            Assert.Contains("[d3d12_xs]", text.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            _ = Native.Kernel32.VirtualFree(held, 0, Native.Win32Constants.MemRelease);
        }
    }

    private static void Probe(nint device, nuint bytes)
    {
        var text = new StringWriter();
        var heaps = new BarHeapMemory(() => device, new LoaderLog(text, null, false)) { Unified = _ => false };

        try
        {
            BarHeapMemory.Enabled = true;
            BarHeapProbe.Enabled = true;
            heaps.Activate();
            nint memory = heaps.Allocate(bytes);

            // No GPU upload heaps on this device, or its mapping does not land where it is held.
            if (memory == 0)
            {
                return;
            }

            Assert.True(heaps.TryGet(memory, out nint buffer, out _));
            Assert.True(BarHeapProbe.Failed == 0, text.ToString());
            long copies = BarHeapMemory.CopiesInto;
            long passed = BarHeapProbe.Passed;
            nint source = DesktopCalls.CreateBuffer(device, new HeapProperties { Type = HeapProperties.Upload }, sizeof(uint), 0, GenericRead);
            *(uint*)DesktopCalls.Map(source) = Marker;

            BarHeapMemory.Copy("test", buffer, Offset, source, 0, sizeof(uint));
            BarHeapMemory.NamedWrite((ulong)memory + Offset, sizeof(uint));

            Assert.Equal(copies + 1, BarHeapMemory.CopiesInto);
            Assert.True(BarHeapProbe.Passed > passed);
            Assert.Equal(0L, BarHeapProbe.Failed);
            Assert.Equal(0L, BarHeapMemory.ViewsOver);
            Assert.Equal(Marker, *(uint*)(memory + (nint)Offset));
        }
        finally
        {
            BarHeapMemory.Enabled = false;
            BarHeapProbe.Enabled = false;
            heaps.Dispose();
        }
    }
}
