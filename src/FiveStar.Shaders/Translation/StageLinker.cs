// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text.RegularExpressions;
using FiveStar.Shaders.Containers;

namespace FiveStar.Shaders.Translation;

/// <summary>
/// Links a translated producer (vertex shader, mesh shader or mesh-fallback vertex shader) to the pixel shader it runs
/// with, so D3D12 finds every pixel-shader input in the register it reads it from. dxc assigns registers in declaration
/// order and never packs elements of different interpolation modes together, so the producer's <c>Out</c> struct is
/// declared as the pixel shader declares its inputs: the same elements in the same order with the same modes, then
/// the producer's other outputs. An input the producer does not write is added: a packed f16 half
/// (<c>ATTRLO</c>/<c>ATTRHI</c>) is computed from the parameter's members, anything else is 0.
/// </summary>
public static partial class StageLinker
{
    private const string Position = "SV_POSITION";
    private const string LowHalf = "ATTRLO";
    private const string HighHalf = "ATTRHI";
    private const string AddedPrefix = "lnk";
    private const string DroppedPrefix = "unread_";
    private const string ReturnAnchor = "\n  return o;";
    private const string StagedAnchor = "\n    verts[in_gi] = o;";
    private const string MeshEntry = "out vertices Out verts[";
    private const string Components = "xyzw";

    // D3D12's mesh output limit; each primitive outputs its cull flag, one scalar.
    private const int MeshOutputBytes = 32768;
    private const int ScalarBytes = 4;

    // HLSL scalar type per DXIL signature component type (1 uint, 2 int, 3 float, 4..6 their 16-bit forms).
    private static readonly string[] ScalarTypes = ["float", "uint", "int", "float", "min16uint", "min16int", "min16float"];

    /// <summary>An added f16 input: the low or the high halves of a parameter's channels, or both packed (<see cref="HalfPacking"/>).</summary>
    private enum HalfForm
    {
        Low,
        High,
        Packed,
    }

    /// <summary>The producer HLSL with its <c>Out</c> struct laid out for the consumer's PSV0 input elements.</summary>
    public static string Link(string producerHlsl, IReadOnlyList<PsvElement> consumerInputs)
    {
        return Link(producerHlsl, consumerInputs, dropUnread: false);
    }

    /// <summary>
    /// As <see cref="Link(string, IReadOnlyList{PsvElement})"/>; with <paramref name="dropUnread"/> the outputs the
    /// consumer does not read (but the position) leave the <c>Out</c> struct and are written to static variables
    /// instead, so a mesh shader's outputs fit its 32 KB.
    /// </summary>
    public static string Link(string producerHlsl, IReadOnlyList<PsvElement> consumerInputs, bool dropUnread)
    {
        var match = OutStructPattern().Match(producerHlsl);

        if (!match.Success)
        {
            throw new UnsupportedProgramException("no Out struct");
        }

        var group = match.Groups["members"];
        var layout = new Layout(group.Value.Split('\n').Select(Parse).ToList());

        foreach (var element in consumerInputs)
        {
            layout.Place(element);
        }

        var dropped = new List<OutStructMember>();

        if (dropUnread)
        {
            dropped = layout.Unplaced().Where(member => member.Semantic != Position).ToList();
        }

        var lines = layout.Lines().Where(line => !dropped.Exists(member => line.Trim() == member.Declaration));
        var linked = producerHlsl[..group.Index] + string.Join("\n", lines) + producerHlsl[(group.Index + group.Length)..];

        foreach (var half in layout.Halves)
        {
            linked = CopyHalf(linked, layout.Members, half);
        }

        linked = OutputNarrowing.Apply(linked, layout.Narrowed);
        linked = Drop(linked, dropped);

        if (dropUnread)
        {
            return CullByIndices(linked);
        }

        return linked;
    }

    /// <summary>
    /// A mesh program on its own with its last outputs (never a system value) written to static variables until its
    /// outputs fit the 32 KB of its group; as it is when they fit. For its own compile only, which gives a pipeline the
    /// signature its link is decided by: a pixel shader reading a dropped output gets the producer linked from the
    /// full source (MSNC_VS_MirrorReflectionPedTransformSkinDecalsD exports 16 params and failed to compile at all).
    /// </summary>
    public static string FitMeshOutputs(string hlsl)
    {
        hlsl = CullByIndices(hlsl);
        var entry = MeshCountsPattern().Match(hlsl);
        var match = OutStructPattern().Match(hlsl);

        if (!entry.Success || !match.Success)
        {
            return hlsl;
        }

        var vertices = int.Parse(entry.Groups["vertices"].Value, CultureInfo.InvariantCulture);
        var primitives = int.Parse(entry.Groups["primitives"].Value, CultureInfo.InvariantCulture);
        var lines = match.Groups["members"].Value.Split('\n');
        var members = lines.Select(Parse).ToList();
        var scalars = members.Sum(Scalars);
        var dropped = new List<OutStructMember>();

        for (var index = members.Count - 1; index >= 0 && ((scalars * vertices) + primitives) * ScalarBytes > MeshOutputBytes; index--)
        {
            if (!members[index].Semantic.StartsWith("SV_", StringComparison.Ordinal))
            {
                dropped.Add(members[index]);
                scalars -= Scalars(members[index]);
            }
        }

        if (dropped.Count == 0)
        {
            return hlsl;
        }

        var kept = lines.Where(line => !dropped.Exists(member => Parse(line).Name == member.Name));
        var group = match.Groups["members"];

        return Drop(hlsl[..group.Index] + string.Join("\n", kept) + hlsl[(group.Index + group.Length)..], dropped);
    }

    /// <summary>
    /// A mesh program whose vertex outputs fit 32 KB only without the cull flag of each primitive: it outputs no
    /// primitive attributes, and a culled primitive gets the degenerate indices (0, 0, 0) instead, which cover no pixel
    /// (PS_DeferredPedDecalTextured reads 15 whole params: 64 scalars a vertex, 32 KB with nothing left for the flags).
    /// As it is otherwise.
    /// </summary>
    private static string CullByIndices(string hlsl)
    {
        var entry = MeshCountsPattern().Match(hlsl);
        var match = OutStructPattern().Match(hlsl);

        if (!entry.Success || !match.Success)
        {
            return hlsl;
        }

        var vertices = int.Parse(entry.Groups["vertices"].Value, CultureInfo.InvariantCulture);
        var primitives = int.Parse(entry.Groups["primitives"].Value, CultureInfo.InvariantCulture);
        var scalars = match.Groups["members"].Value.Split('\n').Select(Parse).Sum(Scalars);

        if (((scalars * vertices) + primitives) * ScalarBytes <= MeshOutputBytes || scalars * vertices * ScalarBytes > MeshOutputBytes)
        {
            return hlsl;
        }

        hlsl = PrimitiveOutputPattern().Replace(hlsl, string.Empty);

        return CullWritePattern().Replace(hlsl, "if (${cull}) { tris[in_gi] = uint3(0u, 0u, 0u); }");
    }

    /// <summary>The 4-byte scalars of an output: its vector width times its array length.</summary>
    private static int Scalars(OutStructMember member)
    {
        var shape = Regex.Match(member.Declaration, @"^[a-z]+?(?<width>[234]?)\s+\w+(?:\[(?<rows>\d+)\])?");
        var width = 1;
        var rows = 1;

        if (shape.Groups["width"].Length > 0)
        {
            width = int.Parse(shape.Groups["width"].Value, CultureInfo.InvariantCulture);
        }

        if (shape.Groups["rows"].Success)
        {
            rows = int.Parse(shape.Groups["rows"].Value, CultureInfo.InvariantCulture);
        }

        return width * rows;
    }

    /// <summary>Writes and reads of dropped outputs go to a static variable of their type each.</summary>
    private static string Drop(string hlsl, List<OutStructMember> dropped)
    {
        if (dropped.Count == 0)
        {
            return hlsl;
        }

        var statics = new System.Text.StringBuilder();

        foreach (var member in dropped)
        {
            var type = member.Declaration[..member.Declaration.IndexOf(' ', StringComparison.Ordinal)];
            var variable = $"{DroppedPrefix}{member.Name}";
            statics.Append(CultureInfo.InvariantCulture, $"static {type} {variable};\n");
            hlsl = Regex.Replace(hlsl, $@"(?:verts\[in_gi\]|\bo)\.{Regex.Escape(member.Name)}\b", variable);
        }

        var at = OutStructPattern().Match(hlsl).Index;

        return hlsl.Insert(at, statics.ToString());
    }

    /// <summary>
    /// Whether the desktop runtime links the stages as compiled: every allocated interpolated or position input of the
    /// consumer is an output of the producer with the same semantic, in the same register, covering its components.
    /// The runtime compares no interpolation modes (docs/shader-translation.md, Linkage).
    /// </summary>
    public static bool Links(IReadOnlyList<PsvElement> producerOutputs, IReadOnlyList<PsvElement> consumerInputs)
    {
        foreach (var input in consumerInputs)
        {
            if (!input.Allocated || input.SemanticKind is not (PsvSemanticKind.Arbitrary or PsvSemanticKind.Position))
            {
                continue;
            }

            var covered = producerOutputs.Any(output => output.Allocated
                && output.SemanticKind == input.SemanticKind
                && string.Equals(output.Name, input.Name, StringComparison.OrdinalIgnoreCase)
                && output.SemanticIndex == input.SemanticIndex
                && output.StartRow == input.StartRow
                && output.Rows >= input.Rows
                && output.StartColumn <= input.StartColumn
                && output.StartColumn + output.Columns >= input.StartColumn + input.Columns);

            if (!covered)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The pixel shader HLSL without the <c>PSIn</c> members it never reads (signature registers declared only for the
    /// layout, f16 halves below the ones it reads): a producer linked to it then exports only what it reads. A mesh
    /// program has 32 KB for the outputs of its 128 vertices, which the full layout passes.
    /// </summary>
    public static string TrimInputs(string pixelHlsl)
    {
        var match = PixelInputPattern().Match(pixelHlsl);

        if (!match.Success)
        {
            throw new UnsupportedProgramException("no PSIn struct");
        }

        var group = match.Groups["members"];
        var kept = group.Value.Split('\n').Where(line =>
        {
            var member = MemberPattern().Match(line);

            return !member.Success
                || member.Groups["semantic"].Value.StartsWith("SV_", StringComparison.OrdinalIgnoreCase)
                || pixelHlsl.Contains($"pin.{member.Groups["name"].Value}", StringComparison.Ordinal);
        });

        return HalfPacking.ApplyOverBudget(InputNarrowing.Apply(pixelHlsl[..group.Index] + string.Join("\n", kept) + pixelHlsl[(group.Index + group.Length)..]));
    }

    /// <summary>A key for the consumer inputs a link depends on: producers linked to equal inputs are the same.</summary>
    public static string InputsKey(IReadOnlyList<PsvElement> consumerInputs)
    {
        return string.Join(";", consumerInputs.Select(input =>
            $"{input.Name}{input.SemanticIndex}:{(int)input.SemanticKind}:{input.StartRow}:{input.Rows}:{input.StartColumn}:{input.Columns}:{input.ComponentType}:{input.InterpolationMode}:{input.Allocated}"));
    }

    private static OutStructMember Parse(string line)
    {
        var member = MemberPattern().Match(line);

        if (!member.Success)
        {
            throw new UnsupportedProgramException($"Out member not understood: {line.Trim()}");
        }

        var index = 0;

        if (member.Groups["index"].Length > 0)
        {
            index = int.Parse(member.Groups["index"].Value, CultureInfo.InvariantCulture);
        }

        return new OutStructMember(member.Groups["declaration"].Value, member.Groups["name"].Value, member.Groups["semantic"].Value.ToUpperInvariant(), index);
    }

    /// <summary>Writes an added f16 half from the members of its parameter register (all of them 0 when it has none).</summary>
    private static string CopyHalf(string hlsl, IReadOnlyList<OutStructMember> members, (string Member, int Register, HalfForm Kind, int Columns) half)
    {
        var parameter = new Regex($@"^(?:p{half.Register}_(?<mask>[xyzw]+)|param{half.Register})$");
        var sources = members.Select(member => (Member: member, Match: parameter.Match(member.Name))).Where(entry => entry.Match.Success).ToList();

        if (sources.Count == 0)
        {
            return hlsl;
        }

        var gathered = string.Concat(sources.Select(entry => Gather(entry.Member.Name, entry.Match.Groups["mask"].Value)));
        var statement = $"\n  {{ float4 lk = 0;{gathered} o.{half.Member} = {HalfValue("lk", half.Kind, half.Columns)}; }}";

        // Vertex shaders fill o and return it; staging mesh shaders fill o and store it.
        if (!hlsl.Contains(MeshEntry, StringComparison.Ordinal))
        {
            var end = hlsl.LastIndexOf(ReturnAnchor, StringComparison.Ordinal);

            if (end < 0)
            {
                throw new UnsupportedProgramException("no return of the Out struct");
            }

            return hlsl.Insert(end, statement);
        }

        var staged = hlsl.LastIndexOf(StagedAnchor, StringComparison.Ordinal);

        if (staged >= 0)
        {
            return hlsl.Insert(staged, statement);
        }

        // Mesh shaders that write their outputs at each export: copy the half where its parameter is exported.
        var export = new Regex($@"(verts\[in_gi\]\.(?:p{half.Register}_[xyzw]+|param{half.Register})\s*=[^;]*;)");

        return export.Replace(hlsl, $"$1 verts[in_gi].{half.Member} = {HalfValue("_e", half.Kind, half.Columns)};");
    }

    /// <summary>An added half's value from its parameter's channels: the low or high f16 as a float, or both packed.</summary>
    private static string HalfValue(string channels, HalfForm kind, int columns)
    {
        return kind switch
        {
            HalfForm.Low => $"f16tof32(asuint({channels}))",
            HalfForm.High => $"f16tof32(asuint({channels}) >> 16)",
            _ => $"asuint({channels}).{Components[..Math.Clamp(columns, 1, Components.Length)]}",
        };
    }

    private static HalfForm HalfKind(string semantic)
    {
        return semantic switch
        {
            LowHalf => HalfForm.Low,
            HighHalf => HalfForm.High,
            _ => HalfForm.Packed,
        };
    }

    private static string Gather(string member, string mask)
    {
        if (mask.Length == 0)
        {
            return $" lk = asfloat(o.{member});";
        }

        return $" lk.{mask} = asfloat(o.{member});";
    }

    private static string Added(PsvElement element, int number)
    {
        var type = ScalarTypes[Math.Clamp(element.ComponentType, 0, ScalarTypes.Length - 1)];

        if (element.Columns > 1)
        {
            type += element.Columns.ToString(CultureInfo.InvariantCulture);
        }

        var array = string.Empty;

        if (element.Rows > 1)
        {
            array = $"[{element.Rows}]";
        }

        return $"{type} {AddedPrefix}{number}{array} : {element.Name}{element.SemanticIndex};";
    }

    [GeneratedRegex(@"out vertices Out verts\[(?<vertices>\d+)\].*?out primitives MSPrim prims\[(?<primitives>\d+)\]")]
    private static partial Regex MeshCountsPattern();

    [GeneratedRegex(@", out primitives MSPrim prims\[\d+\]")]
    private static partial Regex PrimitiveOutputPattern();

    [GeneratedRegex(@"prims\[in_gi\]\.cull = (?<cull>[^;]+);")]
    private static partial Regex CullWritePattern();

    [GeneratedRegex(@"^struct Out \{\n(?<members>.*?)\n\};", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex OutStructPattern();

    [GeneratedRegex(@"^struct PSIn \{\n(?<members>.*?)\n\};", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex PixelInputPattern();

    [GeneratedRegex(@"^\s*(?:(?:nointerpolation|linear|noperspective|centroid|sample)\s+)*(?<declaration>\w+\s+(?<name>\w+)(?:\[\d+\])?\s*:\s*(?<semantic>[A-Za-z_]\w*?)(?<index>\d*)\s*;)\s*$")]
    private static partial Regex MemberPattern();

    /// <summary>The members in their new order, the added ones and the f16 halves still to compute.</summary>
    private sealed class Layout
    {
        private readonly List<string> _lines = [];
        private readonly HashSet<OutStructMember> _placed = [];

        public Layout(List<OutStructMember> members)
        {
            Members = members;
        }

        public List<OutStructMember> Members { get; }

        public List<(string Member, int Register, HalfForm Kind, int Columns)> Halves { get; } = [];

        /// <summary>Producer members declared narrower, as wide as the consumer reads them (<see cref="OutputNarrowing"/>).</summary>
        public List<(OutStructMember Member, int Width)> Narrowed { get; } = [];

        /// <summary>Declares the producer member of one consumer element, or adds one.</summary>
        public void Place(PsvElement element)
        {
            if (element.SemanticKind == PsvSemanticKind.Position)
            {
                Take(Members.FirstOrDefault(member => member.Semantic == Position), string.Empty);

                return;
            }

            if (element.SemanticKind != PsvSemanticKind.Arbitrary)
            {
                return;
            }

            var name = element.Name.ToUpperInvariant();
            var prefix = InterpolationModes.Prefix(element.InterpolationMode);
            var member = Members.FirstOrDefault(member => member.Semantic == name && member.SemanticIndex == element.SemanticIndex && !_placed.Contains(member));

            if (member is not null)
            {
                int columns = 0;

                if (element.Rows == 1)
                {
                    columns = element.Columns;
                }

                Take(member, prefix, columns);

                return;
            }

            var number = _lines.Count;
            _lines.Add("  " + prefix + Added(element, number));

            if (name is LowHalf or HighHalf or HalfPacking.PackedSemantic)
            {
                Halves.Add(($"{AddedPrefix}{number}", element.SemanticIndex, HalfKind(name), element.Columns));
            }
        }

        /// <summary>The producer's members the consumer reads none of.</summary>
        public IEnumerable<OutStructMember> Unplaced()
        {
            return Members.Where(member => !_placed.Contains(member));
        }

        /// <summary>The placed members, then the producer's other members in their order.</summary>
        public IEnumerable<string> Lines()
        {
            return _lines.Concat(Members.Where(member => !_placed.Contains(member)).Select(member => "  " + member.Declaration));
        }

        /// <summary>Declares a producer member, narrowed to <paramref name="columns"/> when the consumer reads fewer (0: as declared).</summary>
        private void Take(OutStructMember? member, string prefix, int columns = 0)
        {
            if (member is null || !_placed.Add(member))
            {
                return;
            }

            var narrowed = OutputNarrowing.Narrowed(member, columns);

            if (narrowed is null)
            {
                _lines.Add("  " + prefix + member.Declaration);

                return;
            }

            Narrowed.Add((member, columns));
            _lines.Add("  " + prefix + narrowed);
        }
    }
}
