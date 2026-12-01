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

    /// <summary>DXGI_FORMAT_R32G32_FLOAT: the DLL's CPU rehydration reads x and y and puts z at 0.</summary>
    private const uint VertexR32G32 = 16;

    /// <summary>DXGI_FORMAT_R32G32B32_FLOAT and its stride: what a packed stream is decoded to.</summary>
    private const uint VertexR32G32B32 = 6;
    private const ulong Float3Stride = 12;

    /// <summary>A packed position stream's header in the 32 bytes before it (docs/models.md): the axis word and the 4.0 mark.</summary>
    private const ulong PackedHeaderBytes = 0x20;
    private const int PackedAxisOffset = 0x0C;
    private const int PackedMarkOffset = 0x1C;
    private const uint PackedLastAxis = 2;
    private const float PackedMark = 4.0f;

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
            string? refused = TranslateMeshlets(copy, stride, memory, owned);

            if (refused != null)
            {
                return refused;
            }

            return UnpackInto(geometry, copy, memory, owned);
        }

        bool mapped = Translate(copy + VertexStartOffset, vertices, memory)
            && Translate(copy + IndexBufferOffset, indices, memory)
            && Translate(copy + TransformOffset, TransformSize, memory);

        if (!mapped)
        {
            return "geometry buffers not mapped";
        }

        return UnpackInto(geometry, copy, memory, owned);
    }

    /// <summary>
    /// For a geometry whose stream holds packed positions (<see cref="Unpack"/>): the copy names a float3 stream of ours
    /// (R32G32B32_FLOAT, stride 12) decoded from it, as the DLL's CPU rehydration would read the format as two floats and
    /// z = 0. The stream is added to <paramref name="owned"/>; null when done or not packed, else why not.
    /// </summary>
    private static string? UnpackInto(byte* geometry, byte* copy, GameMemorySource memory, List<nint> owned)
    {
        string? refused = Unpack(geometry, memory, *(uint*)(copy + VertexCountOffset), out float[]? positions);

        if (refused != null || positions == null)
        {
            return refused;
        }

        nint stream = (nint)NativeMemory.Alloc((nuint)Math.Max(positions.Length, 1), sizeof(float));
        owned.Add(stream);
        positions.AsSpan().CopyTo(new Span<float>((void*)stream, positions.Length));

        *(uint*)(copy + VertexFormatOffset) = VertexR32G32B32;
        *(ulong*)(copy + VertexStrideOffset) = Float3Stride;
        *(ulong*)(copy + VertexStartOffset) = (ulong)stream;

        return null;
    }

    /// <summary>
    /// The first <paramref name="count"/> positions of a geometry whose vertex format is R32G32_FLOAT with stride 8 and
    /// whose stream has a packed-position header in the 32 bytes before it (docs/models.md, <see cref="PackedPositions"/>):
    /// in one boot every such geometry had the header and no float3 geometry did, so those streams are packed positions,
    /// not two floats. <paramref name="positions"/> is null for any other geometry; the result says why a packed stream
    /// could not be read.
    /// </summary>
    private static string? Unpack(byte* geometry, GameMemorySource memory, ulong count, out float[]? positions)
    {
        positions = null;
        ulong stream = *(ulong*)(geometry + VertexStartOffset);

        if (*(uint*)(geometry + VertexFormatOffset) != VertexR32G32 || *(ulong*)(geometry + VertexStrideOffset) != PackedPositions.Stride)
        {
            return null;
        }

        byte* header = PackedHeader(stream, memory);

        if (header == null)
        {
            return null;
        }

        ulong bytes = count * PackedPositions.Stride;
        byte* data = bytes <= int.MaxValue ? memory.Find(stream, bytes) : null;

        if (data == null && bytes != 0)
        {
            return "packed position stream unreadable";
        }

        positions = PackedPositions.Decode(new ReadOnlySpan<byte>(header, PackedPositions.HeaderBytes), new ReadOnlySpan<byte>(data, (int)bytes), (int)count);

        return null;
    }

    /// <summary>The packed-position header in the 32 bytes before <paramref name="stream"/>, or null when there is none.</summary>
    private static byte* PackedHeader(ulong stream, GameMemorySource memory)
    {
        byte* header = stream < PackedHeaderBytes ? null : memory.Find(stream - PackedHeaderBytes, PackedHeaderBytes);

        if (header == null || *(uint*)(header + PackedAxisOffset) > PackedLastAxis || *(float*)(header + PackedMarkOffset) != PackedMark)
        {
            return null;
        }

        return header;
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
        string? refused = ExpandMeshlets(copy, memory, out int[] list);

        if (refused != null)
        {
            return refused;
        }

        ulong reach = Reach(list);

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
    /// The triangle list of the meshlet buffer <paramref name="geometry"/>'s index buffer names (<see cref="Meshlets"/>,
    /// its size from its header), as vertex indices; null when done, else why not.
    /// </summary>
    private static string? ExpandMeshlets(byte* geometry, GameMemorySource memory, out int[] list)
    {
        list = [];
        ulong address = *(ulong*)(geometry + IndexBufferOffset);
        byte* header = memory.Find(address, Meshlets.HeaderBytes);
        long size = header == null ? 0 : Meshlets.Size(new ReadOnlySpan<byte>(header, Meshlets.HeaderBytes));
        byte* buffer = size > 0 && size <= LargestMeshletBuffer ? memory.Find(address, (ulong)size) : null;

        if (buffer == null)
        {
            return "meshlet buffer unreadable";
        }

        try
        {
            list = Meshlets.Triangles(new ReadOnlySpan<byte>(buffer, (int)size), int.MaxValue);
        }
        catch (ModelFormatException)
        {
            return "meshlet buffer malformed";
        }

        return null;
    }

    /// <summary>One past the highest vertex <paramref name="list"/> names; 0 for an empty list.</summary>
    private static ulong Reach(int[] list)
    {
        if (list.Length == 0)
        {
            return 0;
        }

        return (ulong)list.Max() + 1;
    }

    /// <summary>
    /// For the log, on a geometry of vertex format R32G32_FLOAT or with stride bit 15 set: whether the 32 bytes before
    /// its vertex stream hold a packed-position header (docs/models.md: axis word at +0x0C at most 2, 4.0 at +0x1C),
    /// which would make the stream packed positions rather than what its format says; empty for any other geometry.
    /// </summary>
    private static string PackedProbe(byte* geometry, GameMemorySource memory)
    {
        ulong stream = *(ulong*)(geometry + VertexStartOffset);
        ulong stride = *(ulong*)(geometry + VertexStrideOffset);

        if (*(uint*)(geometry + VertexFormatOffset) != VertexR32G32 && stride < FlaggedStride)
        {
            return string.Empty;
        }

        byte* header = stream < PackedHeaderBytes ? null : memory.Find(stream - PackedHeaderBytes, PackedHeaderBytes);

        if (header == null)
        {
            return ", the 32 bytes before the stream unreadable";
        }

        if (*(uint*)(header + PackedAxisOffset) <= PackedLastAxis && *(float*)(header + PackedMarkOffset) == PackedMark)
        {
            return ", a packed-position header before the stream";
        }

        return ", no packed-position header before the stream";
    }

    /// <summary>
    /// Appends the triangles of <paramref name="geometry"/> (geometry desc <paramref name="index"/>), read from game
    /// memory; false when a buffer is unreadable or a format unsupported. A meshlet geometry is read through the
    /// triangle list its meshlet buffer expands to, as the rehydration hands it to the DLL.
    /// </summary>
    public static bool TryAppend(byte* geometry, uint index, GameMemorySource memory, List<BvhTriangle> triangles)
    {
        var shape = Shape.Of(geometry, memory);

        if (shape.Refused != null || !TriangleDecoder.IsSupported(shape.VertexFormat, shape.IndexFormat) || shape.VertexBytes > int.MaxValue)
        {
            return false;
        }

        byte* vertices = Locate(geometry + VertexStartOffset, shape.VertexBytes, memory, out bool vertexOk);
        byte* transform = Locate(geometry + TransformOffset, TransformSize, memory, out bool transformOk);
        byte* indices = null;
        bool indexOk = true;

        if (shape.Expanded == null)
        {
            indices = Locate(geometry + IndexBufferOffset, IndexSize(shape.IndexFormat) * shape.IndexCount, memory, out indexOk);
        }

        if (!vertexOk || !indexOk || !transformOk)
        {
            return false;
        }

        ReadOnlySpan<byte> vertexBytes = Bytes(vertices, shape.VertexBytes);
        uint vertexFormat = shape.VertexFormat;
        ulong stride = shape.Stride;

        if (Unpack(geometry, memory, shape.VertexCount, out float[]? positions) != null)
        {
            return false;
        }

        if (positions != null)
        {
            vertexBytes = MemoryMarshal.AsBytes(positions.AsSpan());
            vertexFormat = VertexR32G32B32;
            stride = Float3Stride;
        }

        var buffers = new TriangleBuffers(
            vertexBytes,
            (int)stride,
            vertexFormat,
            shape.VertexCount,
            IndexBytes(indices, shape),
            shape.IndexFormat,
            shape.IndexCount,
            MemoryMarshal.Cast<byte, float>(Bytes(transform, TransformSize)),
            index,
            *(geometry + FlagsOffset));

        return TriangleDecoder.Append(triangles, buffers);
    }

    /// <summary>The vertex format of a geometry desc.</summary>
    public static uint VertexFormat(byte* geometry)
    {
        return *(uint*)(geometry + VertexFormatOffset);
    }

    /// <summary>The console address of a geometry desc's vertex stream.</summary>
    public static ulong StreamAddress(byte* geometry)
    {
        return *(ulong*)(geometry + VertexStartOffset);
    }

    /// <summary>
    /// For a translated copy (<see cref="Translate(byte*, byte*, GameMemorySource, List{nint})"/>) whose stream is R32G32B32_FLOAT: its CPU stream, stride, vertex
    /// count and transform (null when none); false for any other format.
    /// </summary>
    public static bool Float3Stream(byte* copy, out byte* stream, out ulong stride, out uint vertices, out float* transform)
    {
        stream = *(byte**)(copy + VertexStartOffset);
        stride = *(ulong*)(copy + VertexStrideOffset);
        vertices = *(uint*)(copy + VertexCountOffset);
        transform = *(float**)(copy + TransformOffset);

        return *(uint*)(copy + VertexFormatOffset) == VertexR32G32B32;
    }

    /// <summary>The index bytes the decoder reads: the expanded list of a meshlet geometry, else the game's buffer at <paramref name="indices"/>.</summary>
    private static ReadOnlySpan<byte> IndexBytes(byte* indices, Shape shape)
    {
        if (shape.Expanded != null)
        {
            return MemoryMarshal.AsBytes(shape.Expanded.AsSpan());
        }

        return Bytes(indices, IndexSize(shape.IndexFormat) * shape.IndexCount);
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

        if (type != Triangles)
        {
            return $"geometry type {type}";
        }

        var shape = Shape.Of(geometry, memory);
        string probe = PackedProbe(geometry, memory);

        if (shape.Refused != null)
        {
            return $"{shape.Refused}{probe}";
        }

        if (!TriangleDecoder.IsSupported(shape.VertexFormat, shape.IndexFormat))
        {
            return $"vertex format {shape.VertexFormat}, index format {shape.IndexFormat}, stride {shape.Stride} not read";
        }

        byte* stream = Locate(geometry + VertexStartOffset, shape.VertexBytes, memory, out bool vertexOk);
        _ = Locate(geometry + TransformOffset, TransformSize, memory, out bool transformOk);
        bool indexOk = true;

        if (shape.Expanded == null)
        {
            _ = Locate(geometry + IndexBufferOffset, IndexSize(shape.IndexFormat) * shape.IndexCount, memory, out indexOk);
        }

        if (!vertexOk || shape.VertexBytes > int.MaxValue)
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

        if (Bytes(stream, shape.VertexBytes).IndexOfAnyExcept((byte)0) < 0)
        {
            return $"{Blank}{probe}";
        }

        return $"{Holds}{probe}";
    }

    /// <summary>
    /// What a geometry desc gives the CPU builder: formats, counts and stride, with a meshlet buffer already expanded
    /// to an R32_UINT list (<see cref="Expanded"/>) and the vertex count then the list's reach; <see cref="Refused"/>
    /// says why it cannot be read when it cannot.
    /// </summary>
    private readonly record struct Shape(uint VertexFormat, uint IndexFormat, uint IndexCount, uint VertexCount, ulong Stride, int[]? Expanded, string? Refused)
    {
        public ulong VertexBytes => Stride * VertexCount;

        public static Shape Of(byte* geometry, GameMemorySource memory)
        {
            uint vertexFormat = *(uint*)(geometry + VertexFormatOffset);
            uint indexFormat = *(uint*)(geometry + IndexFormatOffset);
            uint indexCount = *(uint*)(geometry + IndexCountOffset);
            uint vertexCount = *(uint*)(geometry + VertexCountOffset);
            ulong stride = *(ulong*)(geometry + VertexStrideOffset);

            if (stride >= FlaggedStride)
            {
                return new Shape(vertexFormat, indexFormat, indexCount, vertexCount, stride, null, $"vertex format {vertexFormat}, stride 0x{stride:x}: bit 15 set");
            }

            if (indexFormat != MeshletBuffer)
            {
                return new Shape(vertexFormat, indexFormat, indexCount, vertexCount, stride, null, null);
            }

            string? refused = ExpandMeshlets(geometry, memory, out int[] list);

            return new Shape(vertexFormat, IndexR32, (uint)list.Length, (uint)Reach(list), stride, list, refused);
        }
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
