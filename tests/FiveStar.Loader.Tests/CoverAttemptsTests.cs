// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.D3D12X;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>Game memory is covered with a buffer once, and a thread that asks while another covers it gets that cover.</summary>
public sealed class CoverAttemptsTests
{
    private const nint Allocation = 0x7ff0_0000;
    private const int Threads = 8;

    [Fact]
    public void Threads_that_miss_while_another_covers_the_allocation_all_find_it_covered()
    {
        var attempts = new CoverAttempts();
        using var started = new ManualResetEventSlim();
        int covers = 0;

        bool Cover()
        {
            Interlocked.Increment(ref covers);
            started.Set();
            Thread.Sleep(50);

            return true;
        }

        // The first thread is inside the cover when the others ask: they were told "tried" and found no range.
        bool[] covered = new bool[Threads];
        var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() => covered[i] = attempts.Cover(Allocation, Cover))).ToArray();
        threads[0].Start();
        started.Wait();

        foreach (var thread in threads.Skip(1))
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        Assert.All(covered, Assert.True);
        Assert.Equal(1, covers);
        Assert.True(attempts.TryGet(Allocation, out bool known) && known);
    }

    [Fact]
    public void A_cover_that_failed_is_not_tried_again()
    {
        var attempts = new CoverAttempts();
        Assert.False(attempts.TryGet(Allocation, out _));

        Assert.False(attempts.Cover(Allocation, () => false));
        Assert.False(attempts.Cover(Allocation, () => true));
        Assert.True(attempts.TryGet(Allocation, out bool covered));
        Assert.False(covered);
    }
}
