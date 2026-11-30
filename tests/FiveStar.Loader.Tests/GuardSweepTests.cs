// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>The stability report's sweep finds pages left read-only that no write guard owns.</summary>
public sealed unsafe class GuardSweepTests
{
    private const nuint PageBytes = 0x10000;
    private const int Pages = 4;

    /// <summary>winnt.h PAGE_READONLY.</summary>
    private const uint ReadOnly = 0x02;

    [Fact]
    public void A_read_only_page_without_a_guard_bit_is_counted_and_a_guarded_one_is_not()
    {
        nint memory = Kernel32.VirtualAlloc(0, PageBytes * Pages, Win32Constants.MemReserveCommit, Win32Constants.PageReadWrite);
        nint second = memory + (nint)PageBytes;
        nint fourth = memory + (nint)(PageBytes * (Pages - 1));
        uint old;

        Assert.Equal(0, GuardSweep.Count((ulong)memory, PageBytes * Pages, _ => false));

        Assert.NotEqual(0, Kernel32.VirtualProtect(second, PageBytes, ReadOnly, &old));
        Assert.NotEqual(0, Kernel32.VirtualProtect(fourth, PageBytes, ReadOnly, &old));

        Assert.Equal(2, GuardSweep.Count((ulong)memory, PageBytes * Pages, _ => false));
        Assert.Equal(1, GuardSweep.Count((ulong)memory, PageBytes * Pages, page => page == second));
        Assert.Equal(0, GuardSweep.Count((ulong)memory, PageBytes * (Pages - 1), page => page == second));
    }

    [Fact]
    public void Memory_mapped_read_only_from_the_start_is_not_counted()
    {
        nint memory = Kernel32.VirtualAlloc(0, PageBytes * Pages, Win32Constants.MemReserveCommit, ReadOnly);

        Assert.NotEqual(0, memory);
        Assert.Equal(0, GuardSweep.Count((ulong)memory, PageBytes * Pages, _ => false));
    }
}
