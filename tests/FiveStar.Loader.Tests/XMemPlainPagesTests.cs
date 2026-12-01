// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Memory;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims;
using FiveStar.Loader.Shims.D3D12X;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// <c>--plain-video-pages</c>: a write-combined, GPU-writable range the game reserves anew has its GPU home in a default
/// heap. The page logic runs with recorded copies; the heap and its copies on the machine's adapter with
/// FIVESTAR_BAR_HARDWARE=1.
/// </summary>
[Collection(nameof(GpuUploadHeapsTests))]
public sealed unsafe class XMemPlainPagesTests
{
    private const ulong Page = 0x10000;
    private const ulong RangeBytes = 0x2000000;
    private const uint Reserve64K = 0x20402000;
    private const ulong RangeFlags = 0x23;
    private const uint WriteCombinedGraphics = 0x2404;
    private const uint CachedGraphics = 0x2004;
    private const uint Marker = 0x51ECE5;
    private const nint StandInHeap = 0x1234;

    [Fact]
    public void The_gpu_reaches_a_mapped_page_in_the_heap_and_a_cpu_read_of_ours_gets_the_section_and_is_counted()
    {
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var copies = new List<XMemPlainCopy>();
        nint range = Range(memory, _ => StandInHeap, copies, WriteCombinedGraphics);

        ulong* frames = stackalloc ulong[2];
        ulong count = 2;
        Assert.Equal(1, memory.AllocatePages(0x380, &count, frames));
        Assert.True(memory.WriteFrames(frames + 1, 0, BitConverter.GetBytes(Marker)));

        // A zero frame into a new heap page needs no copy; one with bytes is copied in.
        Assert.Equal(range, memory.MapPages(range, 2, frames));
        Assert.Equal(1L, memory.PlainPages.BoundZero);
        Assert.Equal(1L, memory.PlainPages.CopiedIn);
        Assert.Equal(new XMemPlainCopy(StandInHeap, Page, copies[0].Section, copies[0].SectionOffset, 0, Page, false), Assert.Single(copies));

        Assert.True(memory.TryLocate(range + (nint)Page + 8, out var chunk, out ulong offset));
        Assert.Equal(StandInHeap, chunk.Heap);
        Assert.Equal(Page + 8, offset);

        Assert.True(memory.TryLocateCpu(range + (nint)Page, out var section, out ulong inSection));
        Assert.Equal(0, section.Heap);
        Assert.Equal(Marker, *(uint*)(section.Window + (nint)inSection));
        Assert.Equal(Marker, *(uint*)(range + (nint)Page));
        Assert.Equal(1L, memory.PlainPages.CpuReads);
        Assert.Equal(0L, memory.PlainPages.CpuReadsUnderBuffers);

        memory.PlainPages.NoteBuffer(chunk, Page, Page);
        Assert.True(memory.TryLocateCpu(range + (nint)Page, out _, out _));
        Assert.Equal(1L, memory.PlainPages.CpuReadsUnderBuffers);
    }

    [Fact]
    public void A_bound_frame_is_reached_in_the_heap_wherever_it_is_mapped_and_goes_back_to_its_section_when_the_ranges_page_changes()
    {
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var copies = new List<XMemPlainCopy>();
        nint range = Range(memory, _ => StandInHeap, copies, WriteCombinedGraphics);

        ulong* frames = stackalloc ulong[2];
        ulong count = 2;
        Assert.Equal(1, memory.AllocatePages(0x380, &count, frames));
        Assert.Equal(range + (nint)Page, memory.MapPages(range + (nint)Page, 1, frames));
        Assert.Empty(copies);

        // A page-list write into the bound frame: its bytes are copied into the heap.
        Assert.True(memory.WriteFrames(frames, 16, BitConverter.GetBytes(Marker)));
        Assert.Equal((16UL, 4UL, false), (copies[^1].InPage, copies[^1].Bytes, copies[^1].Back));

        // Mapped a second time elsewhere (the game's aliases): the GPU reaches the same heap page there, nothing is copied.
        nint other = memory.VirtualAlloc(0, (nuint)Page, Reserve64K, 0x21, 0x4);
        Assert.Equal(other, memory.MapPages(other, 1, frames));
        Assert.True(memory.TryLocate(other + 8, out var alias, out ulong aliasOffset));
        Assert.Equal((StandInHeap, Page + 8), (alias.Heap, aliasOffset));
        Assert.Equal((1L, 1), (memory.PlainPages.MappedElsewhere, copies.Count));

        // The range's page remapped: the first frame goes back to its section and is reached there again; the second
        // comes in by a copy, as the heap page is no longer new.
        Assert.Equal(range + (nint)Page, memory.MapPages(range + (nint)Page, 1, frames + 1));
        Assert.Equal((true, false), (copies[^2].Back, copies[^1].Back));
        Assert.Equal((1L, 1L), (memory.PlainPages.CopiedBack, memory.PlainPages.CopiedIn));
        Assert.True(memory.TryLocate(other, out var section, out _));
        Assert.Equal(0, section.Heap);

        // Unmapped: back again, and nothing is located there.
        Assert.Equal(range + (nint)Page, memory.MapPages(range + (nint)Page, 1, null));
        Assert.Equal(2L, memory.PlainPages.CopiedBack);
        Assert.Equal(0, memory.PlainPages.Bound);
        Assert.False(memory.TryLocate(range + (nint)Page, out _, out _));
    }

    [Fact]
    public void A_range_without_a_heap_and_a_cached_range_stay_system_memory()
    {
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var copies = new List<XMemPlainCopy>();
        nint refused = Range(memory, _ => 0, copies, WriteCombinedGraphics);
        nint cached = Range(memory, _ => StandInHeap, copies, CachedGraphics);

        ulong* frames = stackalloc ulong[2];
        ulong count = 2;
        Assert.Equal(1, memory.AllocatePages(0x380, &count, frames));
        Assert.Equal(refused, memory.MapPages(refused, 1, frames));
        Assert.Equal(cached, memory.MapPages(cached, 1, frames + 1));

        Assert.True(memory.TryLocate(refused, out var first, out _));
        Assert.True(memory.TryLocate(cached, out var second, out _));
        Assert.Equal((0, 0), (first.Heap, second.Heap));
        Assert.Equal(0, memory.PlainPages.Bound);
    }

    [Fact]
    public void With_a_part_only_its_pages_have_the_plain_home()
    {
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var copies = new List<XMemPlainCopy>();
        XMemPlainPages.Part = (Page, 2 * Page);
        nint range;

        try
        {
            range = Range(memory, _ => StandInHeap, copies, WriteCombinedGraphics);
        }
        finally
        {
            XMemPlainPages.Part = default;
        }

        ulong* frames = stackalloc ulong[4];
        ulong count = 4;
        Assert.Equal(1, memory.AllocatePages(0x380, &count, frames));
        Assert.Equal(range, memory.MapPages(range, 4, frames));
        Assert.Equal(2, memory.PlainPages.Bound);

        Assert.True(memory.TryLocate(range, out var before, out _));
        Assert.True(memory.TryLocate(range + (nint)Page, out var first, out ulong firstOffset));
        Assert.True(memory.TryLocate(range + (nint)(2 * Page), out var second, out ulong secondOffset));
        Assert.True(memory.TryLocate(range + (nint)(3 * Page), out var after, out _));
        Assert.Equal((0, StandInHeap, StandInHeap, 0), (before.Heap, first.Heap, second.Heap, after.Heap));
        Assert.Equal((0UL, Page), (firstOffset, secondOffset));
    }

    [Fact]
    public void A_cpu_touch_of_a_bound_frame_is_counted_once_and_the_read_goes_on()
    {
        // The handler stays registered for the test host: only addresses inside the guarded range are taken.
        _ = Kernel32.AddVectoredExceptionHandler(1, MemoryCensusTests.Emit([0x31, 0xC0, 0xC3]));
        using var memory = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        nint range = Range(memory, _ => StandInHeap, [], WriteCombinedGraphics);

        ulong* frames = stackalloc ulong[1];
        ulong count = 1;
        Assert.Equal(1, memory.AllocatePages(0x380, &count, frames));
        Assert.True(memory.WriteFrames(frames, 0, BitConverter.GetBytes(Marker)));

        XMemPlainPages.Guarded = true;
        uint first;
        uint second;
        string summary;

        try
        {
            // Hits other tests left in the ring are not of a bound frame: drained first, not counted.
            Assert.Equal(range, memory.MapPages(range, 1, frames));
            memory.PlainPages.DrainTouches();
            first = Volatile.Read(ref *(uint*)range);
            second = Volatile.Read(ref *(uint*)(range + 4));
            summary = memory.PlainPages.Summary;
        }
        finally
        {
            XMemPlainPages.Guarded = false;
            CensusGuards.SetRange(0, 0);
        }

        Assert.Equal((Marker, 0u), (first, second));
        Assert.Equal(1L, memory.PlainPages.CpuTouches);
        Assert.Contains("1 CPU touches of guarded views (0 by the game, 0 writes", summary, StringComparison.Ordinal);
    }

    /// <summary>On the machine's own adapter, only with FIVESTAR_BAR_HARDWARE=1: a frame's bytes reach the default heap and come back to another frame's section.</summary>
    [Fact]
    public void On_the_hardware_adapter_a_frame_is_copied_into_the_default_heap_and_back()
    {
        if (Environment.GetEnvironmentVariable("FIVESTAR_BAR_HARDWARE") != "1")
        {
            return;
        }

        Vortice.Direct3D12.D3D12.D3D12CreateDevice((Vortice.DXGI.IDXGIAdapter?)null, Vortice.Direct3D.FeatureLevel.Level_12_1, out Vortice.Direct3D12.ID3D12Device? hardware).CheckError();

        using (hardware)
        {
            // A card without room, then a unified-memory adapter: no heap, the range stays system memory, and the log says why.
            var text = new StringWriter();
            var log = new LoaderLog(text, null, false);
            using var memory = new XMemPhysicalMemory(log);
            using var heaps = new PlainHeapMemory(() => hardware!.NativePointer, new SectionHeaps(log), log) { Room = _ => false, Unified = _ => false };
            Assert.Equal(0, heaps.Create(RangeBytes));
            Assert.Contains("does not fit the GPU's local budget with 1 GiB to spare: system memory instead", text.ToString(), StringComparison.Ordinal);

            heaps.Room = _ => true;
            heaps.Unified = _ => true;
            Assert.Equal(0, heaps.Create(RangeBytes));
            Assert.Contains("unified memory, which the GPU reads as its own: the range stays system memory in place", text.ToString(), StringComparison.Ordinal);

            heaps.Unified = _ => false;
            nint heap = heaps.Create(RangeBytes);
            Assert.NotEqual(0, heap);

            ulong* frames = stackalloc ulong[2];
            ulong count = 2;
            Assert.Equal(1, memory.AllocatePages(0x380, &count, frames));
            Assert.True(memory.WriteFrames(frames, 64, BitConverter.GetBytes(Marker)));

            nint views = memory.VirtualAlloc(0, (nuint)(2 * Page), Reserve64K, 0x21, 0x4);
            Assert.Equal(views, memory.MapPages(views, 2, frames));
            Assert.True(memory.TryLocate(views, out var from, out ulong fromOffset));
            Assert.True(memory.TryLocate(views + (nint)Page, out var to, out ulong toOffset));

            Assert.True(heaps.Copy(new XMemPlainCopy(heap, Page, from, fromOffset, 0, Page, false)));
            Assert.True(heaps.Copy(new XMemPlainCopy(heap, Page, to, toOffset, 0, Page, true)));
            Assert.Equal(Marker, *(uint*)(views + (nint)Page + 64));
        }
    }

    /// <summary>A range reserved anew with <paramref name="protect"/> while the option is on, its heaps from <paramref name="heaps"/> and its copies recorded.</summary>
    private static nint Range(XMemPhysicalMemory memory, Func<ulong, nint> heaps, List<XMemPlainCopy> copies, uint protect)
    {
        XMemPlainPages.Enabled = true;
        memory.PlainPages.Heaps = heaps;
        memory.PlainPages.Copies = copy =>
        {
            copies.Add(copy);

            return true;
        };

        try
        {
            return memory.VirtualAlloc(0, (nuint)RangeBytes, Reserve64K, RangeFlags, protect);
        }
        finally
        {
            XMemPlainPages.Enabled = false;
        }
    }
}
