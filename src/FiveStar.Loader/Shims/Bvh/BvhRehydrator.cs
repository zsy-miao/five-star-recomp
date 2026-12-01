// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Pipelines;
using FiveStar.Loader.Shims.D3D12X.Resources;

namespace FiveStar.Loader.Shims.Bvh;

/// <summary>
/// RehydrateRaytracingAccelerationStructureBatched2X on the CPU: each serialized BLAS goes through the shipped DLL's
/// own CPU rehydration (<see cref="ConsoleBvhModule.Rehydrate"/>) on a copy of its build desc whose console GPU
/// addresses (destination, transform, index and vertex buffers) are replaced by the CPU addresses of the same memory.
/// The result is the console's AMD-layout BLAS in game memory, where the translated shaders read it. Every range the
/// rehydration touches is checked readable first; a desc that fails is skipped and reported once.
/// </summary>
internal sealed unsafe class BvhRehydrator
{
    // D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC (d3d12.h): Dest, Inputs (Type, Flags, NumDescs,
    // DescsLayout, pGeometryDescs), Source, Scratch.
    private const int DescSize = 0x30;
    private const int DestOffset = 0x00;
    private const int TypeOffset = 0x08;
    private const int CountOffset = 0x10;
    private const int LayoutOffset = 0x14;
    private const int GeometriesOffset = 0x18;
    private const int SourceOffset = 0x20;

    /// <summary>D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL.</summary>
    private const uint BottomLevel = 1;

    /// <summary>D3D12_ELEMENTS_LAYOUT_ARRAY_OF_POINTERS.</summary>
    private const uint ArrayOfPointers = 1;

    private readonly ConsoleBvhModule _module;
    private readonly GameMemorySource _memory;
    private readonly OnceLog _once;
    private readonly BvhCounters _counters;
    private readonly object _gate = new();
    private readonly List<nint> _owned = [];
    private byte* _desc;
    private byte* _geometries;
    private uint _geometryCapacity;

    public BvhRehydrator(ConsoleBvhModule module, GameMemorySource memory, OnceLog once, BvhCounters counters)
    {
        _module = module;
        _memory = memory;
        _once = once;
        _counters = counters;
    }

    /// <summary>Notes where each structure is written; null in tests.</summary>
    public StructureAddresses? Addresses { get; init; }

    /// <summary>Compares packed-position geometry with the serialized header's bounds; null in tests.</summary>
    public PackedCheck? Packed { get; init; }

    /// <summary>Rehydrates <paramref name="count"/> descs; <paramref name="sources"/> optionally holds their CPU source addresses.</summary>
    public int Rehydrate(uint count, byte* descs, ulong* sources)
    {
        int result = HResult.Ok;
        long start = Stopwatch.GetTimestamp();

        lock (_gate)
        {
            for (uint i = 0; i < count; i++)
            {
                byte* desc = descs + ((nint)i * DescSize);
                ulong source = sources != null ? sources[i] : *(ulong*)(desc + SourceOffset);
                int one = RehydrateOne(desc, source);

                if (HResult.Failed(one) && result == HResult.Ok)
                {
                    result = one;
                }
            }
        }

        _counters.Spent(start);

        return result;
    }

    private int RehydrateOne(byte* desc, ulong sourceAddress)
    {
        byte* header = _memory.Find(sourceAddress, SerializedBvhHeader.Size);

        if (header == null || !SerializedBvhHeader.IsSerialized(header) || *(uint*)(desc + TypeOffset) != BottomLevel)
        {
            return Skip("not a readable serialized BLAS", HResult.InvalidArgument);
        }

        ulong size = SerializedBvhHeader.TotalSize(header);
        byte* source = _memory.Find(sourceAddress, size);
        byte* dest = _memory.Find(*(ulong*)(desc + DestOffset), size);

        if (source == null || dest == null)
        {
            return Skip("source or destination not mapped", HResult.Ok);
        }

        string? refused = TranslateGeometries(desc);
        int result = HResult.Ok;

        try
        {
            if (refused != null)
            {
                return Skip(refused, HResult.Ok);
            }

            Packed?.Compare(source, _geometries, *(byte**)(desc + GeometriesOffset), *(uint*)(desc + LayoutOffset) == ArrayOfPointers, *(uint*)(desc + CountOffset));
            PrepareDesc(desc, dest, source, _geometries);
            result = _module.Rehydrate(_desc);
        }
        finally
        {
            FreeOwned();
        }

        if (HResult.Failed(result))
        {
            return Skip($"the DLL's rehydration failed (0x{result:X8})", result);
        }

        _counters.RehydrationWritten();
        Addresses?.Written("rehydrated BLAS", *(ulong*)(desc + DestOffset), size);

        return result;
    }

    private void PrepareDesc(byte* desc, byte* dest, byte* source, byte* geometries)
    {
        if (_desc == null)
        {
            _desc = (byte*)NativeMemory.AllocZeroed(DescSize);
        }

        new ReadOnlySpan<byte>(desc, DescSize).CopyTo(new Span<byte>(_desc, DescSize));
        *(ulong*)(_desc + DestOffset) = (ulong)dest;
        *(uint*)(_desc + LayoutOffset) = 0;
        *(ulong*)(_desc + GeometriesOffset) = (ulong)geometries;
        *(ulong*)(_desc + SourceOffset) = (ulong)source;
    }

    /// <summary>
    /// Fills <see cref="_geometries"/> with the desc's geometry array with CPU addresses, as one contiguous array (reserved
    /// before the first copy, so nothing moves while the DLL holds it); null when done, else why not.
    /// </summary>
    private string? TranslateGeometries(byte* desc)
    {
        uint count = *(uint*)(desc + CountOffset);
        bool pointers = *(uint*)(desc + LayoutOffset) == ArrayOfPointers;
        byte* array = *(byte**)(desc + GeometriesOffset);
        Reserve(count);

        for (uint i = 0; i < count; i++)
        {
            byte* geometry = pointers ? ((byte**)array)[i] : array + ((nint)i * TriangleGeometry.Size);
            byte* copy = _geometries + ((nint)i * TriangleGeometry.Size);
            string? refused = TriangleGeometry.Translate(geometry, copy, _memory, _owned);

            if (refused != null)
            {
                return refused;
            }
        }

        return null;
    }

    /// <summary>Frees the index lists made for meshlet geometries once the DLL is done with them.</summary>
    private void FreeOwned()
    {
        foreach (nint block in _owned)
        {
            NativeMemory.Free((void*)block);
        }

        _owned.Clear();
    }

    private void Reserve(uint count)
    {
        if (count <= _geometryCapacity)
        {
            return;
        }

        _geometries = (byte*)NativeMemory.Realloc(_geometries, (nuint)count * TriangleGeometry.Size);
        _geometryCapacity = count;
    }

    private int Skip(string reason, int result)
    {
        _counters.Skipped($"rehydration: {reason}");
        _once.Warn(reason, $"[bvh] rehydration skipped: {reason}");

        return result;
    }
}
