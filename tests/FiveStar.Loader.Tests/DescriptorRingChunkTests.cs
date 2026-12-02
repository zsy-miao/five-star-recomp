// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.D3D12X.Binding;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// The descriptor ring hands each thread its runs from a chunk of its own: threads taking descriptors at once never get
/// the same slot, each thread's runs follow each other within its chunk, and every hand-out of a slot carries a new
/// generation.
/// </summary>
public sealed class DescriptorRingChunkTests
{
    private const uint First = 1000;
    private const uint Size = 4096;
    private const int Threads = 8;
    private const int Runs = 300;

    [Fact]
    public void Threads_taking_descriptors_at_once_never_get_the_same_slot()
    {
        var ring = new DescriptorRing(First, Size);
        var taken = new uint[Threads][];

        Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, thread =>
        {
            var mine = new uint[Runs];

            for (int i = 0; i < Runs; i++)
            {
                mine[i] = ring.Next(1);
            }

            taken[thread] = mine;
        });

        // Under a lap in all, so no slot may come round twice.
        var all = taken.SelectMany(slots => slots).ToList();
        Assert.True(all.Count < Size);
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.All(all, desktop => Assert.InRange(desktop, First, First + Size - 1));

        // Within a chunk a thread's runs follow each other.
        foreach (var slots in taken)
        {
            Assert.Equal(slots[0] + 1, slots[1]);
        }
    }

    [Fact]
    public void Every_hand_out_of_a_slot_has_a_new_generation()
    {
        var ring = new DescriptorRing(First, Size);
        uint desktop = ring.Next(1);
        uint generation = ring.Generation(desktop);
        Assert.NotEqual(0u, generation);

        // A lap later the same slot comes round with another generation.
        uint again = 0;

        for (uint i = 0; i < Size && again != desktop; i++)
        {
            again = ring.Next(1);
        }

        Assert.Equal(desktop, again);
        Assert.NotEqual(generation, ring.Generation(desktop));
        Assert.NotEqual(0u, ring.Generation(desktop));
    }
}
