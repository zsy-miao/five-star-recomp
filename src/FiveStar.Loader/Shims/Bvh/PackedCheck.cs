// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Numerics;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Shims.D3D12X.Resources;

namespace FiveStar.Loader.Shims.Bvh;

/// <summary>
/// With <c>--raytracing</c>, for the log: before the DLL rehydrates a serialized BLAS one of whose geometries was decoded
/// from packed positions (<see cref="TriangleGeometry"/>), the bounds the console's own build stored in the header
/// (dwords 4 to 9) against the bounds of the geometry as handed over (packed positions decoded) and as the DLL would
/// have read it (the stream as two floats, z = 0). Counts how often each reading matches the header, so a boot settles
/// which reading the console used; the first <see cref="Logged"/> and every power of two are logged.
/// </summary>
internal sealed unsafe class PackedCheck
{
    private const int Logged = 8;
    private const int BoundsDword = 4;
    private const int Axes = 3;
    private const uint Float3 = 6;
    private const uint Float2 = 16;
    private const ulong Float2Stride = 8;
    private const int Row1 = 4;
    private const int Row2 = 8;
    private const int Column1 = 1;
    private const int Column2 = 2;
    private const int Column3 = 3;

    /// <summary>A reading matches when every bound is within this share of the header's largest extent.</summary>
    private const float Tolerance = 0.02f;

    private readonly GameMemorySource _memory;
    private readonly LoaderLog _log;
    private long _checked;
    private long _packedMatches;
    private long _floatMatches;

    public PackedCheck(GameMemorySource memory, LoaderLog log)
    {
        _memory = memory;
        _log = log;
    }

    /// <summary>"; packed positions: ..." for the sample line; empty before any check.</summary>
    public string Summary
    {
        get
        {
            long count = Interlocked.Read(ref _checked);

            if (count == 0)
            {
                return string.Empty;
            }

            return string.Create(CultureInfo.InvariantCulture, $"; packed positions against the serialized header's bounds: {count} structures, the packed reading matches {Interlocked.Read(ref _packedMatches)}, the two-float reading {Interlocked.Read(ref _floatMatches)}");
        }
    }

    /// <summary>
    /// Compares, for the serialized header at <paramref name="header"/>, the <paramref name="count"/> geometry copies at
    /// <paramref name="copies"/> (CPU addresses, as handed to the DLL) and the desc's own geometry array at <paramref name="array"/> (an array of pointers when <paramref name="pointers"/>).
    /// </summary>
    public void Compare(byte* header, byte* copies, byte* array, bool pointers, uint count)
    {
        var packed = Bounds.Empty;
        var floats = Bounds.Empty;
        bool any = false;

        for (uint i = 0; i < count; i++)
        {
            byte* copy = copies + ((nint)i * TriangleGeometry.Size);
            byte* original = pointers ? ((byte**)array)[i] : array + ((nint)i * TriangleGeometry.Size);

            if (!TriangleGeometry.Float3Stream(copy, out byte* stream, out ulong stride, out uint vertices, out float* transform))
            {
                return;
            }

            any |= TriangleGeometry.VertexFormat(original) == Float2;
            packed = packed.With(stream, Float3, stride, vertices, transform);
            floats = floats.With(FloatReading(original, stream, vertices), TriangleGeometry.VertexFormat(original), StrideOf(original, stride), vertices, transform);
        }

        if (any)
        {
            Note(header, packed, floats);
        }
    }

    private void Note(byte* header, Bounds packed, Bounds floats)
    {
        var stored = new Bounds(ReadVector(header, BoundsDword), ReadVector(header, BoundsDword + Axes), false);
        long index = Interlocked.Increment(ref _checked);
        bool packedMatch = packed.Matches(stored, Tolerance);
        bool floatMatch = floats.Matches(stored, Tolerance);

        if (packedMatch)
        {
            Interlocked.Increment(ref _packedMatches);
        }

        if (floatMatch)
        {
            Interlocked.Increment(ref _floatMatches);
        }

        if (index <= Logged || BitOperations.IsPow2(index))
        {
            _log.Info($"[bvh] packed check {index}: header bounds {stored}; packed reading {packed} (match {packedMatch}); two-float reading {floats} (match {floatMatch})");
        }
    }

    /// <summary>The CPU address of <paramref name="original"/>'s own stream (read as two floats), or the copy's stream for a float3 geometry.</summary>
    private byte* FloatReading(byte* original, byte* copyStream, uint vertices)
    {
        if (TriangleGeometry.VertexFormat(original) != Float2)
        {
            return copyStream;
        }

        return _memory.Find(TriangleGeometry.StreamAddress(original), vertices * Float2Stride);
    }

    private static ulong StrideOf(byte* original, ulong copyStride)
    {
        if (TriangleGeometry.VertexFormat(original) == Float2)
        {
            return Float2Stride;
        }

        return copyStride;
    }

    private static Vector3 ReadVector(byte* header, int dword)
    {
        float* at = (float*)header + dword;

        return new Vector3(at[0], at[Column1], at[Column2]);
    }

    /// <summary>An axis-aligned box; <see cref="Empty"/> holds nothing, and a null stream makes it <see cref="Invalid"/>.</summary>
    private readonly record struct Bounds(Vector3 Min, Vector3 Max, bool Invalid)
    {
        public static Bounds Empty => new(new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity), false);

        public Bounds With(byte* stream, uint format, ulong stride, uint vertices, float* transform)
        {
            if (stream == null || Invalid)
            {
                return this with { Invalid = true };
            }

            var min = Min;
            var max = Max;

            for (uint v = 0; v < vertices; v++)
            {
                float* at = (float*)(stream + (v * stride));
                float z = format == Float3 ? at[Column2] : 0f;
                var p = Transform(new Vector3(at[0], at[Column1], z), transform);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }

            return new Bounds(min, max, false);
        }

        public bool Matches(Bounds stored, float tolerance)
        {
            var extent = stored.Max - stored.Min;
            float slack = tolerance * MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z));

            return !Invalid
                && Vector3.Abs(Min - stored.Min).X <= slack && Vector3.Abs(Min - stored.Min).Y <= slack && Vector3.Abs(Min - stored.Min).Z <= slack
                && Vector3.Abs(Max - stored.Max).X <= slack && Vector3.Abs(Max - stored.Max).Y <= slack && Vector3.Abs(Max - stored.Max).Z <= slack;
        }

        public override string ToString()
        {
            if (Invalid)
            {
                return "unreadable";
            }

            return string.Create(CultureInfo.InvariantCulture, $"({Min.X:G5}, {Min.Y:G5}, {Min.Z:G5})-({Max.X:G5}, {Max.Y:G5}, {Max.Z:G5})");
        }

        private static Vector3 Transform(Vector3 v, float* m)
        {
            if (m == null)
            {
                return v;
            }

            return new Vector3(
                (m[0] * v.X) + (m[Column1] * v.Y) + (m[Column2] * v.Z) + m[Column3],
                (m[Row1] * v.X) + (m[Row1 + Column1] * v.Y) + (m[Row1 + Column2] * v.Z) + m[Row1 + Column3],
                (m[Row2] * v.X) + (m[Row2 + Column1] * v.Y) + (m[Row2 + Column2] * v.Z) + m[Row2 + Column3]);
        }
    }
}
