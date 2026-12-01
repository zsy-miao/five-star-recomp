// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Loader.Shims.D3D12X.Resources;
using FiveStar.Shaders.Bvh;

namespace FiveStar.Loader.Shims.Bvh;

/// <summary>
/// Where <c>--raytracing</c> wrote acceleration structures and which addresses the game's structure views name, for the
/// log and the sample line. The traversal programs keep 40 bits of a structure's address and read its nodes through the
/// address map (docs/raytracing.md), so a structure at or above 1 TiB, one whose pages the map has no view for, and a
/// view that names no written structure all read as misses. The first <see cref="Logged"/> of each kind are logged,
/// then every power of two.
/// </summary>
internal sealed unsafe class StructureAddresses
{
    /// <summary>The traversal programs build a T# from address bits 39..8 alone: structures must sit below 1 TiB.</summary>
    public const ulong TraversalReach = 1UL << 40;

    private const int Logged = 8;
    private const int GeometriesLogged = 4;

    /// <summary>Header dword 12: the root node pointer; bit 24 of dword 0: still serialized (docs/raytracing.md).</summary>
    private const int RootDword = 12;
    private const uint SerializedFlag = 0x01000000;

    private readonly ConcurrentDictionary<ulong, string> _written = new();
    private readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _geometries = new(StringComparer.Ordinal);
    private readonly GameMemorySource _memory;
    private readonly GameMemoryViews _views;
    private readonly LoaderLog _log;
    private long _beyond;
    private long _unmapped;
    private long _topLevels;
    private long _viewCount;
    private long _viewsOfWritten;
    private long _viewsBeyond;

    public StructureAddresses(GameMemorySource memory, GameMemoryViews views, LoaderLog log)
    {
        _memory = memory;
        _views = views;
        _log = log;
    }

    /// <summary>"; structure addresses: ..." for the sample line; empty before anything was written or viewed.</summary>
    public string Summary
    {
        get
        {
            long views = Interlocked.Read(ref _viewCount);

            if (_written.IsEmpty && views == 0)
            {
                return string.Empty;
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"; structure addresses: {Kinds()} at {_written.Count} addresses, {Interlocked.Read(ref _beyond)} writes at or above 1 TiB, {Interlocked.Read(ref _unmapped)} outside the address map; {views} structure views, {Interlocked.Read(ref _viewsOfWritten)} of a written structure, {Interlocked.Read(ref _viewsBeyond)} at or above 1 TiB{Geometries()}");
        }
    }

    /// <summary>A structure of <paramref name="kind"/> was written at console address <paramref name="address"/>.</summary>
    public void Written(string kind, ulong address, ulong size)
    {
        _written[address] = kind;
        long count = _counts.AddOrUpdate(kind, 1, static (_, value) => value + 1);
        bool mapped = _views.Maps(address, size);

        if (address >= TraversalReach)
        {
            Interlocked.Increment(ref _beyond);
        }

        if (!mapped)
        {
            Interlocked.Increment(ref _unmapped);
        }

        if (Shown(count))
        {
            _log.Info($"[bvh] {kind} {count} written at 0x{address:x} (0x{size:x} bytes): {Where(address, mapped)}");
        }
    }

    /// <summary>
    /// A geometry of a bottom-level desc with build flags <paramref name="flags"/> is in <paramref name="state"/>
    /// (<see cref="TriangleGeometry.State"/>), its vertex stream at console address <paramref name="vertices"/>: counted
    /// by flags and state, the first <see cref="GeometriesLogged"/> of each and every power of two logged.
    /// </summary>
    public void Geometry(uint flags, string state, ulong vertices)
    {
        string key = $"build flags 0x{flags:x}, {state}";
        long count = _geometries.AddOrUpdate(key, 1, static (_, value) => value + 1);

        if (count <= GeometriesLogged || BitOperations.IsPow2(count))
        {
            _log.Info($"[bvh] geometry {count} with {key}: vertex stream at 0x{vertices:x}, {Where(vertices, _views.Maps(vertices, 1))}");
        }
    }

    /// <summary>A top-level structure was built at <paramref name="address"/> from <paramref name="instances"/>: why instances were left out.</summary>
    public void TopLevel(ulong address, IReadOnlyList<BvhInstance> instances)
    {
        long count = Interlocked.Increment(ref _topLevels);

        if (!Shown(count))
        {
            return;
        }

        int kept = 0;
        int ours = 0;
        int beyond = 0;
        var dropped = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (var instance in instances)
        {
            if (instance.BlasRoot == AmdBvhLayout.InvalidNode)
            {
                string reason = Missing(instance.BlasAddress);
                dropped[reason] = dropped.GetValueOrDefault(reason) + 1;

                continue;
            }

            kept++;

            if (_written.ContainsKey(instance.BlasAddress))
            {
                ours++;
            }

            if (instance.BlasAddress >= TraversalReach)
            {
                beyond++;
            }
        }

        string left = "none left out";

        if (dropped.Count > 0)
        {
            left = "left out: " + string.Join(", ", dropped.Select(pair => $"{pair.Key} {pair.Value}"));
        }

        _log.Info($"[bvh] TLAS {count} at 0x{address:x}: {instances.Count} instances, {kept} kept ({ours} of a structure written here, {beyond} with a BLAS at or above 1 TiB); {left}");
    }

    /// <summary>
    /// The game wrote a view of the structure at <paramref name="location"/> (an SRV of dimension 11); its record in the
    /// game's heap, when it has one, now holds <paramref name="word0"/> and <paramref name="word1"/>.
    /// </summary>
    public void View(ulong location, bool gameHeap, uint index, uint word0, uint word1)
    {
        long count = Interlocked.Increment(ref _viewCount);
        bool known = _written.TryGetValue(location, out string? kind);

        if (known)
        {
            Interlocked.Increment(ref _viewsOfWritten);
        }

        if (location >= TraversalReach)
        {
            Interlocked.Increment(ref _viewsBeyond);
        }

        if (!Shown(count))
        {
            return;
        }

        string names = known ? $"a {kind} written here" : "no structure written here";
        string record = gameHeap ? $"game heap index {index}, record dwords 0x{word0:x8} 0x{word1:x8}" : "a desktop heap's descriptor (no record)";
        _log.Info($"[bvh] structure view {count}: Location 0x{location:x} ({names}; {Header(location)}), {Where(location, _views.Maps(location, SerializedBvhHeader.Size))}; {record}");
    }

    /// <summary>"BLAS 12, TLAS 3": the writes by kind.</summary>
    private string Kinds()
    {
        if (_counts.IsEmpty)
        {
            return "nothing written";
        }

        return string.Join(", ", _counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key} {pair.Value}")));
    }

    /// <summary>"; geometries: build flags 0x4, vertex stream holds data 120, ...": the geometries by flags and state, most first.</summary>
    private string Geometries()
    {
        if (_geometries.IsEmpty)
        {
            return string.Empty;
        }

        var parts = _geometries.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal);

        return "; geometries: " + string.Join("; ", parts.Select(pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key} {pair.Value}")));
    }

    private static bool Shown(long count)
    {
        return count <= Logged || BitOperations.IsPow2(count);
    }

    private string Where(ulong address, bool mapped)
    {
        string reach = address >= TraversalReach ? $"at or above 1 TiB (40 bits give 0x{address & (TraversalReach - 1):x})" : "below 1 TiB";
        string map = mapped ? "in the address map" : "no view in the address map";
        string memory = _memory.InReservation(address) ? "XMem reservation" : "memory the game committed";

        return $"{reach}, {map}, {memory}";
    }

    private string Header(ulong address)
    {
        uint* header = (uint*)_memory.Find(address, SerializedBvhHeader.Size);

        if (header == null)
        {
            return "header unreadable";
        }

        return $"header dword 0 0x{header[0]:x8}, root 0x{header[RootDword]:x8}";
    }

    /// <summary>Why an instance's BLAS at <paramref name="address"/> gave no root.</summary>
    private string Missing(ulong address)
    {
        if (address == 0)
        {
            return "null BLAS";
        }

        uint* header = (uint*)_memory.Find(address, SerializedBvhHeader.Size);

        if (header == null)
        {
            return "BLAS header unreadable";
        }

        if (header[0] == 0)
        {
            return "BLAS header zero (never built)";
        }

        if ((header[0] & SerializedFlag) != 0)
        {
            return "BLAS still serialized";
        }

        return "BLAS header not a built one";
    }
}
