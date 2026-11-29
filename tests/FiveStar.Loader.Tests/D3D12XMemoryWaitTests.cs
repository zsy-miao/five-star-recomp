// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Shims;
using FiveStar.Loader.Shims.D3D12X;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>Slot 74 is Wait64BitValueX, a wait the list records, and GPU write access follows the game's allocation flags.</summary>
public sealed unsafe class D3D12XMemoryWaitTests
{
    private const ulong Cell = 0x1475e75d0;
    private const uint GreaterEqual = 7;
    private const uint Flags = 1;

    [Fact]
    public void The_games_slot_74_call_records_a_full_64_bit_greater_or_equal_wait_and_writes_nothing()
    {
        var list = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);

        try
        {
            // 0x142484b0c: (address, 7, value, 1); the 1 is flags, not a mask.
            delegate* unmanaged<XboxObject*, ulong, uint, ulong, uint, int> wait64 = &MemoryWaits.Wait64;
            Assert.Equal(0, wait64(list, Cell, GreaterEqual, 0x1234_0000_0005, Flags));

            var waits = ListMemoryWaits.Of(list);
            Assert.Equal(1, waits->Count);
            Assert.Equal(Cell, waits->Address[0]);
            Assert.Equal(ulong.MaxValue, waits->Mask[0]);
            Assert.True(MemoryComparison.Holds(waits->Comparison[0], 0x1234_0000_0005, waits->Value[0], waits->Mask[0]));
            Assert.False(MemoryComparison.Holds(waits->Comparison[0], 0x0000_0000_0005, waits->Value[0], waits->Mask[0]));

            waits->Reset();
            Assert.Equal(0, waits->Count);
        }
        finally
        {
            NativeMemory.Free(list);
        }
    }

    [Fact]
    public void A_wait_after_the_lists_own_write_is_met_in_order_and_never_and_always_do_not_block()
    {
        var waits = (ListMemoryWaits*)NativeMemory.AllocZeroed((nuint)sizeof(ListMemoryWaits));

        try
        {
            waits->Wrote(Cell);
            Assert.True(waits->HasWritten(Cell));
            Assert.False(waits->HasWritten(Cell + 8));
            Assert.True(waits->Record(Cell + 8, sizeof(ulong), MemoryComparison.GreaterEqual, 1, ulong.MaxValue, 1, Flags));
            Assert.Equal(1, waits->Segment[0]);

            Assert.False(MemoryComparison.Blocks(MemoryComparison.Never));
            Assert.False(MemoryComparison.Blocks(MemoryComparison.Always));
            Assert.True(MemoryComparison.Holds(MemoryComparison.Equal, 0xFFFF_0001, 1, 0xFFFF));
        }
        finally
        {
            NativeMemory.Free(waits);
        }
    }

    [Fact]
    public void A_wait_after_the_lists_own_write_is_kept_when_the_value_written_does_not_meet_it()
    {
        var list = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);
        var other = (XboxObject*)NativeMemory.AllocZeroed(XboxInterfaces.CommandListObjectSize);

        // Cells of this test's own: the writers are kept per address for the whole process, and tests run side by side.
        const ulong Own = 0x7e57_0000_1000;

        try
        {
            // The list writes 5 and then waits: for 5 its own order meets the wait, for 6 another queue has to write.
            MemoryWaitWriters.Wrote(list, Own, 5, sizeof(ulong));
            Assert.True(MemoryWaits.MetByOwnWrite(list, Own, sizeof(ulong), MemoryComparison.GreaterEqual, 5, ulong.MaxValue));
            Assert.False(MemoryWaits.MetByOwnWrite(list, Own, sizeof(ulong), MemoryComparison.GreaterEqual, 6, ulong.MaxValue));
            Assert.False(MemoryWaits.MetByOwnWrite(list, Own + sizeof(ulong), sizeof(ulong), MemoryComparison.GreaterEqual, 6, ulong.MaxValue));

            // A dword written does not tell what a 64-bit wait reads: the wait is kept, not dropped unseen.
            long unknown = MemoryWaits.OwnWritesUnknown;
            MemoryWaitWriters.Wrote(list, Own + 0x10, 5, sizeof(uint));
            Assert.False(MemoryWaits.MetByOwnWrite(list, Own + 0x10, sizeof(ulong), MemoryComparison.GreaterEqual, 6, ulong.MaxValue));
            Assert.True(MemoryWaits.OwnWritesUnknown > unknown);

            // Another list writing the cell since does not hide what this one wrote.
            MemoryWaitWriters.Wrote(other, Own, 9, sizeof(ulong));
            Assert.True(MemoryWaits.MetByOwnWrite(list, Own, sizeof(ulong), MemoryComparison.GreaterEqual, 5, ulong.MaxValue));
            Assert.False(MemoryWaits.MetByOwnWrite(list, Own, sizeof(ulong), MemoryComparison.GreaterEqual, 6, ulong.MaxValue));
        }
        finally
        {
            NativeMemory.Free(list);
            NativeMemory.Free(other);
        }
    }

    [Theory]
    [InlineData(5, 0, false, false)]
    [InlineData(5, 20, false, false)]
    [InlineData(5, 249, false, false)]
    [InlineData(5, 250, false, true)]
    [InlineData(5, 500, true, false)]
    [InlineData(249, 0, true, false)]
    [InlineData(250, 0, true, true)]
    public void A_wait_held_past_a_present_goes_once_submissions_stop_outside_the_throttle_or_after_250_ms(long held, long idle, bool throttling, bool released)
    {
        Assert.Equal(released, MemoryWaits.PresentReleases(held, idle, throttling));
    }

    [Fact]
    public void Present_wait_idle_takes_positive_milliseconds_and_defaults_to_250()
    {
        Assert.Equal(250, new FiveStar.Loader.Host.CommandLineParser([]).Parse().PresentWaitIdleMilliseconds);
        Assert.Equal(60, new FiveStar.Loader.Host.CommandLineParser(["--present-wait-idle", "60"]).Parse().PresentWaitIdleMilliseconds);
        Assert.Throws<FiveStar.Loader.Host.CommandLineException>(() => new FiveStar.Loader.Host.CommandLineParser(["--present-wait-idle", "0"]).Parse());
        Assert.Equal("decorations_", new FiveStar.Loader.Host.CommandLineParser(["--log-file-reads", "decorations_"]).Parse().LogFileReads);
    }

    [Fact]
    public void The_throttle_releases_a_queues_waits_only_for_work_queued_behind_them()
    {
        // A wait deferred with the queue submitted to 10: execute 11 on runs after it, 10 and before did not wait.
        Assert.True(MemoryWaits.Behind(10, 11));
        Assert.False(MemoryWaits.Behind(10, 10));
        Assert.False(MemoryWaits.Behind(10, 3));
    }

    [Theory]
    [InlineData(0x20003000u, 0x2404u, 2)]
    [InlineData(0x20003000u, 0x22004u, 2)]
    [InlineData(0x20406000u, 0x1004u, 1)]
    [InlineData(0x20406000u, 0x8404u, 1)]
    [InlineData(0x20403000u, 0x4u, 0)]
    [InlineData(GraphicsAllocations.MemGraphics | 0x3000u, 0x4u, 2)]
    public void Gpu_access_follows_the_allocation_flags_the_game_passed(uint type, uint protect, int expected)
    {
        Assert.Equal((GraphicsAccess)expected, GraphicsAllocations.Classify(type, protect));
    }
}
