// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text.RegularExpressions;

namespace FiveStar.Shaders.Translation;

/// <summary>
/// Rewrites a translated mesh shader whose output exceeds the PC limit (32 KB of vertices and primitives) into a
/// compute shader plus a vertex-pulling vertex shader. The compute shader has the same body; at SetMeshOutputCounts
/// lane 0 allocates space in the output buffers, and at the end every lane stores its vertex record and triangle. The
/// vertex shader loads the record by SV_VertexID and returns the same Out struct, so the pixel shader links unchanged.
/// The runtime contract (register space 9) is described in docs/shader-translation.md.
/// </summary>
public static partial class MeshComputeFallback
{
    private const int BytesPerComponent = 4;
    private const int IndicesPerTriangle = 3;

    /// <summary>The replay form's buffers after the vertex records' (the fallback table's UAV order).</summary>
    private const uint IndexSlot = 1;
    private const uint CountSlot = 2;

    /// <summary>The compute shader and the vertex shader that replace a translated mesh shader.</summary>
    public static (string Compute, string Vertex) Rewrite(string meshHlsl)
    {
        return Rewrite(meshHlsl, null);
    }

    /// <summary>
    /// The compute form of a translated mesh shader for a replay (<c>fivestar shader replay</c> of a captured mesh draw):
    /// each group writes its vertex records and triangles to a slot of its own, group g at vertex g x max vertices and
    /// index g x max triangles x 3, and its two counts {vertices, triangles} at byte g x 8 of the count buffer, so two
    /// forms of a program can be compared word for word whatever order the groups ran in. Groups are numbered
    /// x + <paramref name="groupsX"/> (y + <paramref name="groupsY"/> z) of the draw's group counts. The three buffers
    /// are read from the descriptor heap at <paramref name="heap"/>, + 1 and + 2 (the mesh fallback table's UAVs), not
    /// bound by register, so the DXIL backend, which takes no bound resources, compiles this form too.
    /// </summary>
    public static string ReplayRewrite(string meshHlsl, uint groupsX, uint groupsY, uint heap)
    {
        return Rewrite(meshHlsl, new ReplaySlots(groupsX, groupsY, heap)).Compute;
    }

    /// <summary>Threads per group, the most vertices and triangles a group writes and the vertex record's bytes.</summary>
    public static (int Threads, int MaxVertices, int MaxPrimitives, int Stride) Shape(string meshHlsl)
    {
        var entry = EntryPattern().Match(meshHlsl);

        if (!entry.Success)
        {
            throw new UnsupportedProgramException("mesh entry point not found");
        }

        return (Number(entry.Groups["threads"].Value), Number(entry.Groups["verts"].Value), Number(entry.Groups["prims"].Value), OutLayout(meshHlsl).Stride);
    }

    private static (string Compute, string Vertex) Rewrite(string meshHlsl, ReplaySlots? replay)
    {
        var paired = meshHlsl.StartsWith(TranslationOptions.PairedLanesComment, StringComparison.Ordinal) || meshHlsl.Contains("\n" + TranslationOptions.PairedLanesComment, StringComparison.Ordinal);

        if (paired)
        {
            meshHlsl = PairedOutputs(meshHlsl);
        }

        var layout = OutLayout(meshHlsl);
        var entry = EntryPattern().Match(meshHlsl);

        if (!entry.Success)
        {
            throw new UnsupportedProgramException("mesh entry point not found");
        }

        var threads = Number(entry.Groups["threads"].Value);
        var maxVertices = Number(entry.Groups["verts"].Value);
        var maxPrimitives = Number(entry.Groups["prims"].Value);
        var bodyStart = entry.Index + entry.Length;

        if (ReturnPattern().IsMatch(meshHlsl[bodyStart..]))
        {
            throw new UnsupportedProgramException("early return in mesh body");
        }

        if (!meshHlsl.TrimEnd().EndsWith('}'))
        {
            throw new UnsupportedProgramException("unexpected tail");
        }

        var head = meshHlsl[..entry.Index];
        var structIndex = head.IndexOf(layout.StructText, StringComparison.Ordinal);
        head = head[..structIndex] + layout.StructText + "\n" + Declarations(layout, maxVertices, maxPrimitives, replay)
            + head[(structIndex + layout.StructText.Length)..];
        head += $"[numthreads({threads}, 1, 1)]\nvoid main(uint3 in_gid : SV_GroupID, uint {entry.Groups["index"].Value} : SV_GroupIndex) {{\n"
            + "  Out vo = (Out)0; uint3 to = uint3(0, 0, 0); bool tc = true;\n";
        var body = meshHlsl[bodyStart..].TrimEnd()[..^1];

        if (paired)
        {
            head += "  Out vo_h = (Out)0; uint3 to_h = uint3(0, 0, 0); bool tc_h = true;\n";
        }

        if (replay is null)
        {
            return (head + RewriteBody(body, Allocation(maxVertices, maxPrimitives)) + Tail(StoreTail, paired), VertexShader(layout));
        }

        head += $"  RWByteAddressBuffer g_msfb_vtx = ResourceDescriptorHeap[{replay.Heap}u];\n"
            + $"  RWByteAddressBuffer g_msfb_idx = ResourceDescriptorHeap[{replay.Heap + IndexSlot}u];\n"
            + $"  RWByteAddressBuffer g_msfb_cnt = ResourceDescriptorHeap[{replay.Heap + CountSlot}u];\n";
        var tail = StoreTail.Replace(StoreCall, ReplayStore(layout), StringComparison.Ordinal);

        return (head + RewriteBody(body, ReplayAllocation(maxVertices, maxPrimitives, replay.X, replay.Y)) + Tail(tail, paired), VertexShader(layout));
    }

    /// <summary>
    /// A paired program (Waves.PairedLanes) without its wave-width guard (the form runs only where hardware waves have
    /// 32 lanes), with the upper lane's outputs, written in blocks where in_gi is the upper lane's thread, in their own
    /// registers (vo_h, to_h, tc_h).
    /// </summary>
    private static string PairedOutputs(string meshHlsl)
    {
        var lines = meshHlsl.Split('\n').Where(line => line.Trim() != PairedGuard).ToList();
        var depth = 0;

        for (var index = 0; index < lines.Count; index++)
        {
            var upper = depth > 0 || lines[index].TrimStart().StartsWith(UpperBlock, StringComparison.Ordinal);

            if (upper)
            {
                depth += lines[index].Count(c => c == '{') - lines[index].Count(c => c == '}');
                lines[index] = UpperOutputs(lines[index]);
            }
        }

        return string.Join("\n", lines);
    }

    private static string UpperOutputs(string line)
    {
        line = CullPattern().Replace(line, "tc_h");
        line = VertexPattern().Replace(line, "vo_h");

        return TrianglePattern().Replace(line, "to_h");
    }

    /// <summary>The store tail, and for a paired program the upper lane's stores before the closing brace.</summary>
    private static string Tail(string tail, bool paired)
    {
        if (!paired)
        {
            return tail;
        }

        var stores = tail[..tail.LastIndexOf('}')];
        var upper = UpperTailPattern().Replace(stores, name => name.Value switch
        {
            "in_gi" => "gi_h",
            "vo" => "vo_h",
            "to" => "to_h",
            _ => "tc_h",
        });

        return stores + upper + "}\n";
    }

    /// <summary>The replay form's vertex store, inline (its buffer is a local of main).</summary>
    private static string ReplayStore(OutLayout layout)
    {
        var stores = layout.Members.Select(member => $" g_msfb_vtx.Store{Suffix(member.Width)}(a + {member.Offset}u, asuint(vo.{member.Name}));");

        return "{ uint a = (g_ms_bv + in_gi) * MSFB_STRIDE;" + string.Concat(stores) + " }";
    }

    /// <summary>
    /// Lane 0 allocates the group's vertices and indices where SetMeshOutputCounts was; a group that does not fit is
    /// dropped, but the triangles it counted stay in the draw arguments.
    /// </summary>
    private static string Allocation(int maxVertices, int maxPrimitives)
    {
        return "  if (in_gi == 0) {\n"
            + $"    uint nv = min(g_ms_nv, {maxVertices}u), np = min(g_ms_np, {maxPrimitives}u), bv, bp, cap_v, cap_i;\n"
            + "    g_msfb_vtx.GetDimensions(cap_v); g_msfb_idx.GetDimensions(cap_i);\n"
            + "    g_msfb_cnt.InterlockedAdd(20, nv, bv); g_msfb_cnt.InterlockedAdd(0, np * 3u, bp);\n"
            + "    g_ms_npr = np;   // triangles counted in the draw arguments, even if the group is dropped\n"
            + "    if ((bv + nv) * MSFB_STRIDE > cap_v || (bp + np * 3u) * 4u > cap_i) { nv = 0; np = 0; }\n"
            + "    g_ms_bv = bv; g_ms_bp = bp; g_ms_nv = nv; g_ms_np = np;\n"
            + "  }\n"
            + "  GroupMemoryBarrierWithGroupSync();";
    }

    /// <summary>The replay's allocation: the group's own slot (<see cref="ReplayRewrite"/>) and its counts.</summary>
    private static string ReplayAllocation(int maxVertices, int maxPrimitives, uint groupsX, uint groupsY)
    {
        return "  if (in_gi == 0) {\n"
            + $"    uint nv = min(g_ms_nv, {maxVertices}u), np = min(g_ms_np, {maxPrimitives}u);\n"
            + $"    uint msfb_group = in_gid.x + {groupsX}u * (in_gid.y + {groupsY}u * in_gid.z);\n"
            + "    g_msfb_cnt.Store2(msfb_group * 8u, uint2(nv, np));\n"
            + $"    g_ms_npr = np; g_ms_bv = msfb_group * {maxVertices}u; g_ms_bp = msfb_group * {maxPrimitives * IndicesPerTriangle}u; g_ms_nv = nv; g_ms_np = np;\n"
            + "  }\n"
            + "  GroupMemoryBarrierWithGroupSync();";
    }

    private static OutLayout OutLayout(string hlsl)
    {
        var match = OutStructPattern().Match(hlsl);

        if (!match.Success)
        {
            throw new UnsupportedProgramException("no Out struct");
        }

        var members = new List<OutMember>();
        var offset = 0;

        foreach (var line in match.Groups[1].Value.Split('\n'))
        {
            var member = MemberPattern().Match(line);

            if (!member.Success)
            {
                throw new UnsupportedProgramException($"Out member not understood: {line.Trim()}");
            }

            var width = member.Groups["width"].Value.Length == 0 ? 1 : Number(member.Groups["width"].Value);
            members.Add(new OutMember(member.Groups["name"].Value, member.Groups[1].Value, width, offset));
            offset += BytesPerComponent * width;
        }

        return new OutLayout(match.Value, members, offset);
    }

    private static string Declarations(OutLayout layout, int maxVertices, int maxPrimitives, ReplaySlots? replay)
    {
        if (replay is not null)
        {
            return string.Join("\n", $"// mesh->compute replay form: vertex record stride {layout.Stride} B, max {maxVertices} vertices / {maxPrimitives} triangles per group, a slot per group", "groupshared uint g_ms_bv, g_ms_bp, g_ms_npr;", $"#define MSFB_STRIDE {layout.Stride}u");
        }

        var lines = new List<string>
        {
            $"// mesh->compute fallback: vertex record stride {layout.Stride} B, max {maxVertices} vertices / {maxPrimitives} triangles per group",
            "RWByteAddressBuffer g_msfb_vtx : register(u0, space9);",
            "RWByteAddressBuffer g_msfb_idx : register(u1, space9);",
            "RWByteAddressBuffer g_msfb_cnt : register(u2, space9);",
            "groupshared uint g_ms_bv, g_ms_bp, g_ms_npr;",
            $"#define MSFB_STRIDE {layout.Stride}u",
            "void msfb_store(uint a, Out o) {",
        };
        lines.AddRange(layout.Members.Select(member => $"  g_msfb_vtx.Store{Suffix(member.Width)}(a + {member.Offset}u, asuint(o.{member.Name}));"));
        lines.Add("}");

        return string.Join("\n", lines);
    }

    private static string RewriteBody(string body, string allocation)
    {
        if (!SetCountsPattern().IsMatch(body))
        {
            throw new UnsupportedProgramException("SetMeshOutputCounts not found");
        }

        body = SetCountsPattern().Replace(body, _ => allocation, 1);
        body = CullPattern().Replace(body, "tc");
        body = VertexPattern().Replace(body, "vo");
        body = TrianglePattern().Replace(body, "to");

        if (AnyOutputPattern().IsMatch(body))
        {
            throw new UnsupportedProgramException("mesh output indexed by something other than in_gi");
        }

        return body;
    }

    private const string PairedGuard = "if (WaveGetLaneCount() != 32u) return;";
    private const string UpperBlock = "{ uint in_gi = gi_h;";

    private const string StoreCall = "msfb_store((g_ms_bv + in_gi) * MSFB_STRIDE, vo);";

    private const string StoreTail =
        "  if (in_gi < g_ms_nv) " + StoreCall + "\n"
        + "  if (in_gi < g_ms_np) {\n"
        + "    uint3 t = (tc ? uint3(0, 0, 0) : min(to, uint3(g_ms_nv - 1, g_ms_nv - 1, g_ms_nv - 1))) + g_ms_bv;\n"
        + "    g_msfb_idx.Store3((g_ms_bp + in_gi * 3u) * 4u, t);\n"
        + "  }\n"
        + "  // a dropped group still owns the index range it added to the draw count: make it degenerate\n"
        + "  // (otherwise stale index data in that range is drawn); out-of-range index reads return 0 anyway\n"
        + "  if (in_gi >= g_ms_np && in_gi < g_ms_npr) {\n"
        + "    uint a = (g_ms_bp + in_gi * 3u) * 4u, cap_i; g_msfb_idx.GetDimensions(cap_i);\n"
        + "    if (a + 12u <= cap_i) g_msfb_idx.Store3(a, uint3(0, 0, 0));\n"
        + "  }\n"
        + "}\n";

    private static string VertexShader(OutLayout layout)
    {
        var lines = new List<string>
        {
            $"// vertex-pulling VS for the mesh->compute fallback (stride {layout.Stride} B)",
            layout.StructText,
            "ByteAddressBuffer g_msfb_vtx_r : register(t0, space9);",
            "Out main(uint vid : SV_VertexID) {",
            $"  Out o = (Out)0; uint a = vid * {layout.Stride}u;",
        };

        foreach (var member in layout.Members)
        {
            var load = $"g_msfb_vtx_r.Load{Suffix(member.Width)}(a + {member.Offset}u)";
            var conversion = member.Type switch
            {
                "float" => "asfloat",
                "int" => "asint",
                _ => string.Empty,
            };
            var value = conversion.Length == 0 ? load : $"{conversion}({load})";
            lines.Add($"  o.{member.Name} = {value};");
        }

        lines.AddRange(["  return o;", "}", string.Empty]);

        return string.Join("\n", lines);
    }

    private static string Suffix(int width)
    {
        if (width > 1)
        {
            return width.ToString(CultureInfo.InvariantCulture);
        }

        return string.Empty;
    }

    private static int Number(string text)
    {
        return int.Parse(text, CultureInfo.InvariantCulture);
    }

    /// <summary>The replay form's group numbering (counts x and y of the draw) and the heap index of its first buffer.</summary>
    private sealed record ReplaySlots(uint X, uint Y, uint Heap);

    [GeneratedRegex(@"^struct Out \{\n(.*?)\n\};", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex OutStructPattern();

    [GeneratedRegex(@"^\s*(?:(?:nointerpolation|linear|noperspective|centroid|sample)\s+)*(float|uint|int)(?<width>[1-4]?)\s+(?<name>\w+)\s*:")]
    private static partial Regex MemberPattern();

    [GeneratedRegex(@"\[numthreads\((?<threads>\d+), 1, 1\)\]\n\[outputtopology\(""triangle""\)\]\nvoid main\(uint3 in_gid : SV_GroupID, uint (?<index>in_gi|in_t) : SV_GroupIndex, out vertices Out verts\[(?<verts>\d+)\], out indices uint3 tris\[(?<prims>\d+)\], out primitives MSPrim prims\[\d+\](?:, in payload LaunchPayload \w+)?\) \{\n")]
    private static partial Regex EntryPattern();

    [GeneratedRegex(@"\b(?:in_gi|vo|to|tc)\b")]
    private static partial Regex UpperTailPattern();

    [GeneratedRegex(@"\breturn\b")]
    private static partial Regex ReturnPattern();

    [GeneratedRegex(@"^ *SetMeshOutputCounts\([^;]*\);", RegexOptions.Multiline)]
    private static partial Regex SetCountsPattern();

    [GeneratedRegex(@"\bprims\[in_gi\]\.cull\b")]
    private static partial Regex CullPattern();

    [GeneratedRegex(@"\bverts\[in_gi\]")]
    private static partial Regex VertexPattern();

    [GeneratedRegex(@"\btris\[in_gi\]")]
    private static partial Regex TrianglePattern();

    [GeneratedRegex(@"\b(verts|tris|prims)\[")]
    private static partial Regex AnyOutputPattern();
}
