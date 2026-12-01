// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Formats.Models;
using FiveStar.Loader.Shims.D3D12X.Resources;
using FiveStar.Shaders.Bvh;

namespace FiveStar.Loader.Shims.Bvh;

/// <summary>
/// D3D12_RAYTRACING_GEOMETRY_DESC with triangles (d3d12.h): Type, Flags, then Transform3x4, IndexFormat, VertexFormat,
/// IndexCount, VertexCount, IndexBuffer, VertexBuffer {StartAddress, StrideInBytes}. Translation swaps its three GPU
/// addresses for the CPU addresses of the same memory, after checking every byte they cover is readable.
/// </summary>
internal static unsafe class TriangleGeometry
{
    public const int Size = 0x38;

    private const int TypeOffset = 0x00;
    private const int FlagsOffset = 0x04;
    private const int TransformOffset = 0x08;
    private const int IndexFormatOffset = 0x10;
    private const int VertexFormatOffset = 0x14;
    private const int IndexCountOffset = 0x18;
    private const int VertexCountOffset = 0x1C;
    private const int IndexBufferOffset = 0x20;
    private const int VertexStartOffset = 0x28;
    private const int VertexStrideOffset = 0x30;

    /// <summary>D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES.</summary>
    private const uint Triangles = 0;

    /// <summary>A row-major 3x4 float matrix.</summary>
    private const ulong TransformSize = 48;

    /// <summary>DXGI_FORMAT_R32_UINT and DXGI_FORMAT_R16_UINT (dxgiformat.h).</summary>
    private const uint IndexR32 = 42;
    private const uint IndexR16 = 57;

    private const ulong WideIndex = 4;
    private const ulong NarrowIndex = 2;

    /// <summary>DXGI_FORMAT_R16_TYPELESS as an index format: the index buffer is a meshlet buffer (<see cref="Meshlets"/>).</summary>
    private const uint MeshletBuffer = 53;

    /// <summary>A meshlet buffer larger than this is not believed (64 MiB; one holds at most 65,535 meshlets).</summary>
    private const long LargestMeshletBuffer = 64L << 20;

    /// <summary>
    /// The title sets bit 15 of some meshlet geometries' strides (0x8008, 0x800C); the DLL's CPU rehydration uses the
    /// stride as it stands, so such a geometry is not handed to it.
    /// </summary>
    private const ulong FlaggedStride = 0x8000;

    /// <summary><see cref="State"/> of a geometry whose vertex stream is all zero, and of one that holds data.</summary>
    public const string Blank = "vertex stream blank";
    public const string Holds = "vertex stream holds data";

    /// <summary>
    /// Copies <paramref name="geometry"/> to <paramref name="copy"/> with CPU addresses, ready for the DLL's CPU
    /// rehydration; null when done, else why not (a range unreadable, a stride or meshlet buffer it cannot take). An
    /// index list made for a meshlet geometry is added to <paramref name="owned"/>; the caller frees it after the call.
    /// </summary>
    public static string? Translate(byte* geometry, byte* copy, GameMemorySource memory, List<nint> owned)
    {
        new ReadOnlySpan<byte>(geometry, Size).CopyTo(new Span<byte>(copy, Size));

        if (*(uint*)(geometry + TypeOffset) != Triangles)
        {
            return "not a triangle geometry";
        }

        ulong stride = *(ulong*)(geometry + VertexStrideOffset);

        if (stride >= FlaggedStride)
        {
            return "vertex stride with bit 15 set";
        }

        ulong vertices = stride * *(uint*)(geometry + VertexCountOffset);
        ulong indices = IndexSize(*(uint*)(geometry + IndexFormatOffset)) * *(uint*)(geometry + IndexCountOffset);

        if (*(uint*)(geometry + IndexFormatOffset) == MeshletBuffer)
        {
            return TranslateMeshlets(copy, stride, memory, owned);
        }

        bool mapped = Translate(copy + VertexStartOffset, vertices, memory)
            && Translate(copy + IndexBufferOffset, indices, memory)
            && Translate(copy + TransformOffset, TransformSize, memory);

        if (!mapped)
        {
            return "geometry buffers not mapped";
        }

        return null;
    }

    /// <summary>
    /// The same for a geometry whose index buffer is a meshlet buffer (<see cref="Meshlets"/>). The DLL's CPU
    /// rehydration reads indices of R32_UINT and R16_UINT only and takes any other format as no indices (vertices 3p,
    /// 3p + 1, 3p + 2 for primitive p): on a meshlet geometry it read vertices that are not the triangle's, past the
    /// stream's end into a page not mapped, and ended the process (issue #64, xboxbvhbuilder.dll RVA 0x16485). The
    /// meshlet buffer (its size from its header) is expanded into an R32_UINT list of ours, which the copy names, and
    /// the vertex stream is checked up to the highest vertex that list names.
    /// </summary>
    private static string? TranslateMeshlets(byte* copy, ulong stride, GameMemorySource memory, List<nint> owned)
    {
        ulong address = *(ulong*)(copy + IndexBufferOffset);
        byte* header = memory.Find(address, Meshlets.HeaderBytes);
        long size = header == null ? 0 : Meshlets.Size(new ReadOnlySpan<byte>(header, Meshlets.HeaderBytes));
        byte* buffer = size > 0 && size <= LargestMeshletBuffer ? memory.Find(address, (ulong)size) : null;

        if (buffer == null)
        {
            return "meshlet buffer unreadable";
        }

        int[] list;

        try
        {
            list = Meshlets.Triangles(new ReadOnlySpan<byte>(buffer, (int)size), int.MaxValue);
        }
        catch (ModelFormatException)
        {
            return "meshlet buffer malformed";
        }

        ulong reach = list.Length == 0 ? 0 : (ulong)list.Max() + 1;

        if (!Translate(copy + VertexStartOffset, stride * reach, memory) || !Translate(copy + TransformOffset, TransformSize, memory))
        {
            return "geometry buffers not mapped";
        }

        nint expanded = (nint)NativeMemory.Alloc((nuint)Math.Max(list.Length, 1), sizeof(uint));
        owned.Add(expanded);
        list.AsSpan().CopyTo(new Span<int>((void*)expanded, list.Length));

        *(uint*)(copy + IndexFormatOffset) = IndexR32;
        *(uint*)(copy + IndexCountOffset) = (uint)list.Length;
        *(uint*)(copy + VertexCountOffset) = (uint)reach;
        *(ulong*)(copy + IndexBufferOffset) = (ulong)expanded;

        return null;
    }

    /// <summary>
    /// Appends the triangles of <paramref name="geometry"/> (geometry desc <paramref name="index"/>), read from game
    /// memory; false when a buffer is unreadable or a format unsupported.
    /// </summary>
    public static bool TryAppend(byte* geometry, uint index, GameMemorySource memory, List<BvhTriangle> triangles)
    {
        if (*(uint*)(geometry + TypeOffset) != Triangles)
        {
            return false;
        }

        uint indexFormat = *(uint*)(geometry + IndexFormatOffset);
        uint vertexFormat = *(uint*)(geometry + VertexFormatOffset);
        uint indexCount = *(uint*)(geometry + IndexCountOffset);
        uint vertexCount = *(uint*)(geometry + VertexCountOffset);
        ulong stride = *(ulong*)(geometry + VertexStrideOffset);

        if (!TriangleDecoder.IsSupported(vertexFormat, indexFormat) || stride > int.MaxValue)
        {
            return false;
        }

        ulong vertexBytes = stride * vertexCount;
        ulong indexBytes = IndexSize(indexFormat) * indexCount;
        byte* vertices = Locate(geometry + VertexStartOffset, vertexBytes, memory, out bool vertexOk);
        byte* indices = Locate(geometry + IndexBufferOffset, indexBytes, memory, out bool indexOk);
        byte* transform = Locate(geometry + TransformOffset, TransformSize, memory, out bool transformOk);

        if (!vertexOk || !indexOk || !transformOk || vertexBytes > int.MaxValue)
        {
            return false;
        }

        var buffers = new TriangleBuffers(
            Bytes(vertices, vertexBytes),
            (int)stride,
            vertexFormat,
            vertexCount,
            Bytes(indices, indexBytes),
            indexFormat,
            indexCount,
            MemoryMarshal.Cast<byte, float>(Bytes(transform, TransformSize)),
            index,
            *(geometry + FlagsOffset));

        return TriangleDecoder.Append(triangles, buffers);
    }

    /// <summary>
    /// For the log (<see cref="StructureAddresses"/>): what stands in the way of reading <paramref name="geometry"/>
    /// (its type, its formats, a range that cannot be read), or for one that can be read whether its vertex stream is
    /// still all zero (<see cref="Blank"/>: nothing has written it yet) or holds data (<see cref="Holds"/>).
    /// <paramref name="vertices"/> gets the stream's console address.
    /// </summary>
    public static string State(byte* geometry, GameMemorySource memory, out ulong vertices)
    {
        vertices = *(ulong*)(geometry + VertexStartOffset);
        uint type = *(uint*)(geometry + TypeOffset);
        uint indexFormat = *(uint*)(geometry + IndexFormatOffset);
        uint vertexFormat = *(uint*)(geometry + VertexFormatOffset);
        ulong stride = *(ulong*)(geometry + VertexStrideOffset);

        if (type != Triangles)
        {
            return $"geometry type {type}";
        }

        if (!TriangleDecoder.IsSupported(vertexFormat, indexFormat) || stride > int.MaxValue)
        {
            return $"vertex format {vertexFormat}, index format {indexFormat}, stride {stride} not read";
        }

        ulong vertexBytes = stride * *(uint*)(geometry + VertexCountOffset);
        ulong indexBytes = IndexSize(indexFormat) * *(uint*)(geometry + IndexCountOffset);
        byte* stream = Locate(geometry + VertexStartOffset, vertexBytes, memory, out bool vertexOk);
        _ = Locate(geometry + IndexBufferOffset, indexBytes, memory, out bool indexOk);
        _ = Locate(geometry + TransformOffset, TransformSize, memory, out bool transformOk);

        if (!vertexOk || vertexBytes > int.MaxValue)
        {
            return "vertex stream unreadable";
        }

        if (!indexOk || !transformOk)
        {
            return "index buffer or transform unreadable";
        }

        if (stream == null)
        {
            return "no vertex stream";
        }

        if (Bytes(stream, vertexBytes).IndexOfAnyExcept((byte)0) < 0)
        {
            return Blank;
        }

        return Holds;
    }

    /// <summary>The bytes at <paramref name="cpu"/>; empty for an absent range.</summary>
    private static ReadOnlySpan<byte> Bytes(byte* cpu, ulong size)
    {
        if (cpu == null)
        {
            return [];
        }

        return new ReadOnlySpan<byte>(cpu, (int)size);
    }

    /// <summary>The CPU address of the range at <paramref name="field"/>: null for an absent address; not ok when unreadable.</summary>
    private static byte* Locate(byte* field, ulong size, GameMemorySource memory, out bool ok)
    {
        ulong address = *(ulong*)field;
        ok = true;

        if (address == 0 || size == 0)
        {
            return null;
        }

        byte* cpu = memory.Find(address, size);
        ok = cpu != null;

        return cpu;
    }

    /// <summary>Replaces the address at <paramref name="field"/>; an absent address (0) or an empty range stays as it is.</summary>
    private static bool Translate(byte* field, ulong size, GameMemorySource memory)
    {
        ulong address = *(ulong*)field;

        if (address == 0 || size == 0)
        {
            return true;
        }

        byte* cpu = memory.Find(address, size);

        if (cpu == null)
        {
            return false;
        }

        *(ulong*)field = (ulong)cpu;

        return true;
    }

    private static ulong IndexSize(uint format)
    {
        if (format == IndexR32)
        {
            return WideIndex;
        }

        if (format == IndexR16)
        {
            return NarrowIndex;
        }

        return 0;
    }
}
