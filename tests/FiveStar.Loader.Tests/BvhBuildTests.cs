// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Shims;
using FiveStar.Loader.Shims.Bvh;
using FiveStar.Loader.Shims.D3D12X.Pipelines;
using FiveStar.Loader.Shims.D3D12X.Resources;
using FiveStar.Shaders.Bvh;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// The CPU path behind BuildRaytracingAccelerationStructureBatched2X: a batched desc as the game fills it, over
/// buffers addressed like game memory, puts the console-layout BLAS of those buffers at the destination and its size
/// in the compacted-size slot; a top-level desc writes nothing.
/// </summary>
public sealed unsafe class BvhBuildTests
{
    private const int DescSize = 0x50;
    private const int GeometrySize = 0x38;
    private const int DestSize = 0x1000;

    private static readonly float[] Positions = [0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0];
    private static readonly uint[] Indices = [0, 1, 2, 1, 3, 2];

    [Fact]
    public void Batched_bottom_level_build_writes_the_structure_and_its_size()
    {
        using var physical = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var builder = new BvhBatchBuilder(new GameMemorySource(physical), null, new OnceLog(new LoaderLog(TextWriter.Null, null, false)), new BvhCounters());
        byte* block = (byte*)NativeMemory.AllocZeroed(DestSize * 2);

        try
        {
            fixed (float* vertices = Positions)
            fixed (uint* indices = Indices)
            {
                byte* geometry = block;
                byte* desc = block + GeometrySize;
                ulong* compacted = (ulong*)(desc + DescSize);
                byte* postbuild = desc + DescSize + sizeof(ulong);
                byte* dest = block + DestSize;

                *(uint*)(geometry + 0x10) = 42;
                *(uint*)(geometry + 0x14) = 6;
                *(uint*)(geometry + 0x18) = (uint)Indices.Length;
                *(uint*)(geometry + 0x1C) = (uint)(Positions.Length / 3);
                *(ulong*)(geometry + 0x20) = (ulong)indices;

                *(ulong*)(geometry + 0x28) = (ulong)vertices;
                *(ulong*)(geometry + 0x30) = 12;

                *(ulong*)desc = (ulong)dest;
                *(uint*)(desc + 0x08) = 1;
                *(uint*)(desc + 0x10) = 1;

                *(ulong*)(desc + 0x18) = (ulong)geometry;
                *(uint*)(desc + 0x30) = 1;
                *(ulong*)(desc + 0x38) = (ulong)postbuild;
                *(ulong*)postbuild = (ulong)compacted;

                Assert.Equal(1, builder.Build(1, desc));
                var expected = XdxrBlas.Build(Triangles(vertices, indices));
                Assert.Equal(expected, new ReadOnlySpan<byte>(dest, expected.Length).ToArray());
                Assert.Equal((ulong)expected.Length, *compacted);
                Assert.Equal(1, builder.Counters.BlasesBuilt);

                *(uint*)(desc + 0x08) = 2;
                Assert.Equal(0, builder.Build(1, desc));
                Assert.Equal(1, builder.Counters.Skips("build: unknown acceleration-structure type"));
                Assert.Equal(1, builder.Counters.BlasesBuilt);
            }
        }
        finally
        {
            NativeMemory.Free(block);
        }
    }

    [Fact]
    public void Top_level_build_counts_the_instances_without_a_built_blas()
    {
        using var physical = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var builder = new BvhBatchBuilder(new GameMemorySource(physical), null, new OnceLog(new LoaderLog(TextWriter.Null, null, false)), new BvhCounters());
        byte* block = (byte*)NativeMemory.AllocZeroed(DestSize * 4);

        try
        {
            fixed (float* vertices = Positions)
            fixed (uint* indices = Indices)
            {
                byte* desc = block;
                byte* instances = block + DescSize;
                byte* built = block + DestSize;
                byte* zeroed = block + (DestSize * 2);
                byte* dest = block + (DestSize * 3);

                XdxrBlas.Build(Triangles(vertices, indices)).CopyTo(new Span<byte>(built, DestSize));

                for (int i = 0; i < 2; i++)
                {
                    byte* instance = instances + (i * InstanceDescs.Size);
                    *(float*)instance = 1;
                    *(float*)(instance + 0x14) = 1;
                    *(float*)(instance + 0x28) = 1;
                    *(ulong*)(instance + 0x38) = (ulong)zeroed;
                }

                *(ulong*)(instances + 0x38) = (ulong)built;

                *(ulong*)desc = (ulong)dest;
                *(uint*)(desc + 0x08) = 0;
                *(uint*)(desc + 0x10) = 2;
                *(ulong*)(desc + 0x18) = (ulong)instances;

                Assert.Equal(1, builder.Build(1, desc));
                Assert.Equal(1, builder.Counters.TlasesBuilt);
                Assert.Equal(0, builder.Counters.BlasesBuilt);
                Assert.Equal(1, builder.Counters.InstancesDropped);
                Assert.StartsWith("ray-tracing structures: 0 BLAS and 1 TLAS built (1 instances without a built BLAS left out)", builder.Counters.Summary);
            }
        }
        finally
        {
            NativeMemory.Free(block);
        }
    }

    /// <summary>
    /// The DLL's CPU rehydration reads no meshlet buffer (it takes the format as no indices), so a meshlet geometry is
    /// handed to it as an R32_UINT list of ours, and its vertex stream is checked up to the highest vertex that list
    /// names; one that reaches a page that is not there is refused, and so is a stride with bit 15 set.
    /// </summary>
    [Fact]
    public void A_meshlet_geometry_is_handed_over_as_an_index_list_checked_up_to_its_highest_vertex()
    {
        const int Page = 0x10000;
        const int Stride = 8;
        const int Declared = 4;

        using var physical = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var memory = new GameMemorySource(physical);
        var owned = new List<nint>();
        nint pages = Native.Kernel32.VirtualAlloc(0, 2 * Page, Native.Win32Constants.MemReserve, Native.Win32Constants.PageNoAccess);
        _ = Native.Kernel32.VirtualAlloc(pages, Page, Native.Win32Constants.MemCommit, Native.Win32Constants.PageReadWrite);
        byte* block = (byte*)NativeMemory.AllocZeroed(0x200);

        try
        {
            // One meshlet of one triangle (local vertices 1, 2, 3) over four remap entries; the four declared vertices
            // end where the first page ends.
            uint* meshlets = (uint*)block;
            meshlets[0] = 0x80000001;
            meshlets[1] = 1;
            meshlets[2] = Declared;
            meshlets[7] = 1 | (2 << 7) | (3 << 14);

            ushort* remap = (ushort*)(block + 12 + 16 + 4);
            remap[1] = 1;
            remap[2] = 2;
            remap[3] = 3;

            byte* geometry = block + 0x100;
            byte* copy = block + 0x180;

            *(uint*)(geometry + 0x10) = 53;
            *(uint*)(geometry + 0x14) = 16;
            *(uint*)(geometry + 0x18) = 3;
            *(uint*)(geometry + 0x1C) = Declared;

            *(ulong*)(geometry + 0x20) = (ulong)meshlets;
            *(ulong*)(geometry + 0x28) = (ulong)pages + Page - (Declared * Stride);
            *(ulong*)(geometry + 0x30) = Stride;

            Assert.Null(TriangleGeometry.Translate(geometry, copy, memory, owned));
            Assert.Equal(42u, *(uint*)(copy + 0x10));
            Assert.Equal(3u, *(uint*)(copy + 0x18));
            Assert.Equal([1, 2, 3], new ReadOnlySpan<int>(*(int**)(copy + 0x20), 3).ToArray());

            remap[3] = 5;
            Assert.Equal("geometry buffers not mapped", TriangleGeometry.Translate(geometry, copy, memory, owned));

            *(ulong*)(geometry + 0x30) = 0x8000 | Stride;
            Assert.Equal("vertex stride with bit 15 set", TriangleGeometry.Translate(geometry, copy, memory, owned));
        }
        finally
        {
            owned.ForEach(list => NativeMemory.Free((void*)list));
            NativeMemory.Free(block);
            _ = Native.Kernel32.VirtualFree(pages, 0, Native.Win32Constants.MemRelease);
        }
    }

    /// <summary>
    /// The CPU builder reads a meshlet geometry through the triangle list its meshlet buffer expands to: one meshlet of
    /// one triangle over local vertices 1, 2, 3, which the remap table sends to vertices 3, 0, 2 of a float3 stream.
    /// A stride with bit 15 set is not read.
    /// </summary>
    [Fact]
    public void The_cpu_builder_reads_a_meshlet_geometry_through_its_remap_table()
    {
        float[] stream = [10, 0, 0, 20, 0, 0, 30, 0, 0, 40, 0, 0];
        using var physical = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var memory = new GameMemorySource(physical);
        var triangles = new List<BvhTriangle>();
        byte* block = (byte*)NativeMemory.AllocZeroed(0x200);

        try
        {
            fixed (float* vertices = stream)
            {
                uint* meshlets = (uint*)block;
                meshlets[0] = 0x80000001;
                meshlets[1] = 1;
                meshlets[2] = 4;
                meshlets[7] = 1 | (2 << 7) | (3 << 14);

                ushort* remap = (ushort*)(block + 12 + 16 + 4);
                remap[1] = 3;
                remap[3] = 2;

                byte* geometry = block + 0x100;
                *(uint*)(geometry + 0x10) = 53;
                *(uint*)(geometry + 0x14) = 6;
                *(uint*)(geometry + 0x18) = 3;
                *(uint*)(geometry + 0x1C) = 4;

                *(ulong*)(geometry + 0x20) = (ulong)meshlets;
                *(ulong*)(geometry + 0x28) = (ulong)vertices;
                *(ulong*)(geometry + 0x30) = 12;

                Assert.True(TriangleGeometry.TryAppend(geometry, 0, memory, triangles));
                Assert.Single(triangles);
                Assert.Equal([40f, 10f, 30f], new[] { triangles[0].V0.X, triangles[0].V1.X, triangles[0].V2.X });

                *(ulong*)(geometry + 0x30) = 0x8000 | 12;
                Assert.False(TriangleGeometry.TryAppend(geometry, 0, memory, triangles));
            }
        }
        finally
        {
            NativeMemory.Free(block);
        }
    }

    /// <summary>
    /// A geometry of vertex format R32G32_FLOAT with stride 8 whose stream has a packed-position header before it is
    /// read as packed positions (docs/models.md), not as two floats: header minimum 0, step 1, field C holding z.
    /// </summary>
    [Fact]
    public void A_packed_position_stream_is_decoded_not_read_as_two_floats()
    {
        using var physical = new XMemPhysicalMemory(new LoaderLog(TextWriter.Null, null, false));
        var memory = new GameMemorySource(physical);
        var triangles = new List<BvhTriangle>();
        byte* block = (byte*)NativeMemory.AllocZeroed(0x200);

        try
        {
            float* header = (float*)block;
            header[3] = BitConverter.UInt32BitsToSingle(2);
            header[4] = 1;
            header[5] = 1;
            header[6] = 1;
            header[7] = 4;

            // Vertices (1, 2, 3), (4, 0, 0), (0, 5, 0): A = x in word 0 bits 8-31, B = y in word 0 bits 0-7, C = z in word 1 bits 16-31.
            uint* stream = (uint*)(block + 0x20);
            stream[0] = (1 << 8) | 2;
            stream[1] = 3 << 16;
            stream[2] = 4 << 8;
            stream[4] = 5;

            byte* geometry = block + 0x100;
            *(uint*)(geometry + 0x14) = 16;
            *(uint*)(geometry + 0x1C) = 3;
            *(ulong*)(geometry + 0x28) = (ulong)stream;
            *(ulong*)(geometry + 0x30) = 8;

            Assert.True(TriangleGeometry.TryAppend(geometry, 0, memory, triangles));
            Assert.Equal(new System.Numerics.Vector3(1, 2, 3), triangles[0].V0);
            Assert.Equal(new System.Numerics.Vector3(4, 0, 0), triangles[0].V1);
            Assert.Equal(new System.Numerics.Vector3(0, 5, 0), triangles[0].V2);
        }
        finally
        {
            NativeMemory.Free(block);
        }
    }

    [Fact]
    public void Counters_list_skips_by_reason_most_frequent_first()
    {
        var counters = new BvhCounters();
        Assert.Equal("ray-tracing structures: none written", counters.Summary);

        counters.Skipped("build: destination not mapped");
        counters.Skipped("rehydration: geometry buffers not mapped");
        counters.Skipped("rehydration: geometry buffers not mapped");
        Assert.Equal("ray-tracing structures: none written; skipped: rehydration: geometry buffers not mapped 2, build: destination not mapped 1", counters.Summary);

        counters.RehydrationWritten();
        counters.Copied();
        counters.Dropped(0);
        Assert.StartsWith("ray-tracing structures: 0 BLAS and 0 TLAS built (0 instances without a built BLAS left out), 1 rehydrated, 1 compacting copies, ", counters.Summary);
    }

    private static List<BvhTriangle> Triangles(float* vertices, uint* indices)
    {
        var triangles = new List<BvhTriangle>();
        var buffers = new TriangleBuffers(
            new ReadOnlySpan<byte>(vertices, Positions.Length * sizeof(float)), 12, 6, (uint)(Positions.Length / 3),
            new ReadOnlySpan<byte>(indices, Indices.Length * sizeof(uint)), 42, (uint)Indices.Length, [], 0, 0);
        TriangleDecoder.Append(triangles, buffers);

        return triangles;
    }
}
