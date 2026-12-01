// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;

namespace FiveStar.Graphics.Replay;

/// <summary>
/// The outputs of a captured mesh draw in its replay's compute form (MeshComputeFallback.ReplayRewrite): the three UAVs
/// of the mesh fallback table, each group's slot in them, and what the counts say.
/// </summary>
public static class MeshReplayOutputs
{
    /// <summary>The vertex records (fallback UAV 0), the triangles (UAV 1) and the counts per group (UAV 2).</summary>
    public const string Vertices = "mesh-vertices";
    public const string Indices = "mesh-indices";
    public const string Counts = "mesh-counts";

    /// <summary>Bytes of one group's counts: {vertices, triangles}.</summary>
    public const int CountBytes = 8;

    private const int IndexBytes = 12;

    /// <summary>The ids in the order of the fallback table's UAVs.</summary>
    public static IReadOnlyList<string> Ids { get; } = [Vertices, Indices, Counts];

    /// <summary>The three outputs' bytes for <paramref name="groups"/> groups of a program with this shape.</summary>
    public static (ulong Vertices, ulong Indices, ulong Counts) Bytes(ulong groups, int maxVertices, int maxPrimitives, int stride)
    {
        return (groups * (ulong)maxVertices * (ulong)stride, groups * (ulong)maxPrimitives * IndexBytes, groups * CountBytes);
    }

    /// <summary>"N groups wrote V vertices and T triangles" from the counts output.</summary>
    public static string Summary(ReadOnlySpan<byte> counts)
    {
        long groups = 0;
        long vertices = 0;
        long triangles = 0;

        for (var at = 0; at + CountBytes <= counts.Length; at += CountBytes)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(counts[at..]);
            uint t = BinaryPrimitives.ReadUInt32LittleEndian(counts[(at + sizeof(uint))..]);

            if (v != 0 || t != 0)
            {
                groups++;
            }

            vertices += v;
            triangles += t;
        }

        return $"{groups} of {counts.Length / CountBytes} groups wrote {vertices} vertices and {triangles} triangles";
    }
}
