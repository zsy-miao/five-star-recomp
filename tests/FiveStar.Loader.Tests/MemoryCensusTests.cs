// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Formats.Memory;
using FiveStar.Loader.Memory;
using FiveStar.Loader.Native;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>The memory census: its counts, its guard handler code and a real guard hit.</summary>
/// <remarks>The guard ring and its range are shared with the plain-page guards' test: one collection, never at once.</remarks>
[Collection(nameof(GpuUploadHeapsTests))]
public sealed unsafe class MemoryCensusTests
{
    private const int ContextBytes = 0x4D0;
    private const int Rip = 0xF8;
    private const uint GuardPage = 0x80000001;
    private const uint AccessViolation = 0xC0000005;
    private const uint PageGuard = 0x100;
    private const int FellThrough = 7;
    private const ulong Low = 0x2_0000_0000;
    private const ulong High = 0x3_0000_0000;

    [Fact]
    public void Counts_land_in_the_blocks_a_range_touches_and_only_those()
    {
        var blocks = new CensusBlocks();
        blocks.AddRange(0x7_0000_FFF0, 0x20, CensusCounter.GpuRead);
        blocks.Bump(0x9_1234_5678, CensusCounter.CpuWrite);
        blocks.Bump(0x9_1234_0000, CensusCounter.CpuWrite);

        var snapshot = blocks.Snapshot();

        Assert.Equal([0x7_0000_0000UL, 0x7_0001_0000UL, 0x9_1234_0000UL], snapshot.Select(b => b.Address));
        Assert.Equal(1u, snapshot[0].Counts[(int)CensusCounter.GpuRead]);
        Assert.Equal(2u, snapshot[2].Counts[(int)CensusCounter.CpuWrite]);
        Assert.Equal(0u, snapshot[2].Counts[(int)CensusCounter.GpuRead]);
    }

    [Fact]
    public void A_guard_hit_in_range_is_noted_and_continued_and_anything_else_falls_through()
    {
        nint memory = Emit([0xB8, FellThrough, 0, 0, 0, 0xC3]);
        var entry = (delegate* unmanaged<void**, int>)memory;
        byte* context = (byte*)NativeMemory.AllocZeroed(ContextBytes);
        ulong* record = stackalloc ulong[8];
        void** pointers = stackalloc void*[2];
        pointers[0] = record;

        pointers[1] = context;
        *(ulong*)(context + Rip) = 0x140001234;
        CensusGuards.SetRange(Low, High);
        uint before = *(uint*)CensusGuards.RingStart;

        *(uint*)record = AccessViolation;
        record[4] = 1;
        record[5] = Low + 0x40;
        int fault = entry(pointers);
        *(uint*)record = GuardPage;
        int hit = entry(pointers);

        record[5] = High;
        int outside = entry(pointers);
        ulong* noted = (ulong*)(CensusGuards.RingStart + 64 + ((before % 4096) * 32));

        Assert.Equal(FellThrough, fault);
        Assert.Equal(-1, hit);
        Assert.Equal(FellThrough, outside);
        Assert.Equal(before + 1, *(uint*)CensusGuards.RingStart);

        Assert.Equal(Low + 0x40, noted[0]);
        Assert.Equal(1UL, noted[1]);
        Assert.Equal(0x140001234UL, noted[2]);
        Assert.Equal((ulong)Kernel32.GetCurrentThreadId(), noted[3]);

        NativeMemory.Free(context);
        _ = Kernel32.VirtualFree(memory, 0, Win32Constants.MemRelease);
    }

    [Fact]
    public void A_read_of_a_guarded_page_is_counted_once_and_the_read_goes_on()
    {
        // The handler stays registered for the test host: only addresses inside the page are taken.
        _ = Kernel32.AddVectoredExceptionHandler(1, Emit([0x31, 0xC0, 0xC3]));
        nint page = Kernel32.VirtualAlloc(0, Win32Constants.PageSize, Win32Constants.MemReserveCommit, Win32Constants.PageReadWrite);
        *(int*)page = 42;
        uint old;
        Assert.NotEqual(0, Kernel32.VirtualProtect(page, Win32Constants.PageSize, Win32Constants.PageReadWrite | PageGuard, &old));

        CensusGuards.SetRange((ulong)page, (ulong)page + Win32Constants.PageSize);
        var guards = new CensusGuards();
        var blocks = new CensusBlocks();
        guards.Drain(new CensusBlocks(), _ => true);

        int first = Volatile.Read(ref *(int*)page);
        int second = Volatile.Read(ref *(int*)page);
        guards.Drain(blocks, _ => true);
        CensusGuards.SetRange(0, 0);

        Assert.Equal(42, first);
        Assert.Equal(42, second);
        var counted = Assert.Single(blocks.Snapshot());
        Assert.Equal(1u, counted.Counts[(int)CensusCounter.CpuRead]);
        Assert.Equal(0u, counted.Counts[(int)CensusCounter.CpuWrite]);
        _ = Kernel32.VirtualFree(page, 0, Win32Constants.MemRelease);
    }

    [Fact]
    public void A_census_file_reads_back_as_written()
    {
        var counts = new uint[CensusFile.Counters.Count];
        counts[(int)CensusCounter.CpuWrite] = 3;
        counts[(int)CensusCounter.Armed] = 2;
        var allocation = new CensusAllocation(0, 0x2_0000_0000, 0x200_0000, "commit", 0x20003000, 0x283, 0x2404);

        var text = new StringWriter();
        new CensusFile(1234, 56.5, [allocation], [new CensusBlock(0x2_0001_0000, 0, counts)]).Write(text);
        var read = CensusFile.Read(new StringReader(text.ToString()));

        Assert.Equal(1234, read.Presents);
        Assert.Equal(allocation, Assert.Single(read.Allocations));
        var block = Assert.Single(read.Blocks);
        Assert.Equal(counts, block.Counts);
        Assert.Equal(CensusUse.CpuToGpu, CensusUses.Of(block, allocation));
    }

    [Fact]
    public void Every_page_is_guarded_once_in_a_stride_of_scans()
    {
        const int Stride = 16;
        const long FirstScan = 5;

        for (ulong page = Low; page < Low + (40 * 0x10000); page += 0x10000)
        {
            int guarded = Enumerable.Range(0, Stride).Count(scan => CensusGuards.Sampled((nint)page, FirstScan + scan, Stride));

            Assert.Equal(1, guarded);
        }
    }

    [Fact]
    public void A_block_gets_the_home_its_class_and_use_name()
    {
        var combined = new CensusAllocation(0, Low, 0x200_0000, "commit", 0x20003000, 0x283, 0x2404);
        var coherent = new CensusAllocation(1, High, 0x200_0000, "commit", 0x20003000, 0x183, 0x22004);
        var pages = new CensusAllocation(2, High * 2, 0x200_0000, "pages", 0x20402000, 0x23, 0x2004);

        Assert.Equal(CensusHome.None, CensusHomes.Of(Block(Low), combined));
        Assert.Equal(CensusHome.VideoThroughBar, CensusHomes.Of(Block(Low, CensusCounter.CpuWrite, CensusCounter.GpuWrite), combined));
        Assert.Equal(CensusHome.SystemInPlace, CensusHomes.Of(Block(High, CensusCounter.CpuWrite, CensusCounter.GpuRead), coherent));
        Assert.Equal(CensusHome.VideoOnly, CensusHomes.Of(Block(High * 2, CensusCounter.GpuRead, CensusCounter.Armed), pages));
        Assert.Equal(CensusHome.SystemInPlace, CensusHomes.Of(Block(High * 2, CensusCounter.GpuRead, CensusCounter.Armed, CensusCounter.CpuRead), pages));
        Assert.Equal(CensusHome.DesktopTexture, CensusHomes.Of(Block(High * 2, CensusCounter.StorageWrite, CensusCounter.Textures), pages));

        Assert.Equal("commit, write-combined, GPU read-write", CensusHomes.Class(combined));
        Assert.Equal("commit, cached coherent, GPU read-write", CensusHomes.Class(coherent));
    }

    /// <summary>A block at <paramref name="address"/> with one count of each of <paramref name="counters"/>.</summary>
    private static CensusBlock Block(ulong address, params CensusCounter[] counters)
    {
        var counts = new uint[CensusFile.Counters.Count];

        foreach (var counter in counters)
        {
            counts[(int)counter] = 1;
        }

        return new CensusBlock(address, 0, counts);
    }

    /// <summary>The census guards' entry code followed by <paramref name="rest"/>, in executable memory.</summary>
    internal static nint Emit(byte[] rest)
    {
        CensusGuards.Enabled = true;
        byte[] code = [.. CensusGuards.EntryCode(), .. rest];
        CensusGuards.Enabled = false;
        nint memory = Kernel32.VirtualAlloc(0, (nuint)code.Length, Win32Constants.MemReserveCommit, Win32Constants.PageExecuteReadWrite);
        Marshal.Copy(code, 0, memory, code.Length);

        return memory;
    }
}
