// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.RegularExpressions;

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>
/// The paired form of a wave64 mesh program for 32-lane hardware waves (docs/shader-waves.md, Paired lanes): one thread
/// runs console lanes n and n + 32 of its console wave, so a 32-lane hardware wave is exactly one console wave and no
/// wave operation exchanges anything between hardware waves. It is a rewrite of the program's emulated native form
/// (VW_EMULATE, VW_GROUP_LANES), whose results are the console's on 64-lane waves:
/// <list type="bullet">
/// <item>the group has half the threads; every per-lane value (vector registers, lane masks and EXEC, values made from
/// them, the lane's thread index) gets a twin for the upper lane, and a statement that touches one runs for the lower
/// lane and then for the upper one; a scalar register stays one value, the console wave's;</item>
/// <item>control flow runs once: every branch, loop and dispatch condition must be the console wave's (a scalar or a
/// wave operation), which holds for both lanes of every thread;</item>
/// <item><c>vw_any</c>, <c>vw_ballot</c> and <c>readfirstlane</c> see both lanes of every thread of the hardware wave
/// (<c>pr_any</c>, <c>pr_ballot</c>, <c>pr_first</c>); <c>lane_bit</c> reads each copy's own console lane;</item>
/// <item>a mesh output written at <c>in_gi</c> is written for the upper lane under the same name (a block where
/// <c>in_gi</c> is the upper lane's thread), so the linker's output trimming covers both.</item>
/// </list>
/// A program is not eligible, and keeps the superstep form, when its native form shares group memory beyond the output
/// counts, exchanges between waves, reads another lane by number (<c>vw_read</c>, quad operations, native wave
/// intrinsics), returns early, calls a wave operation under a
/// lane's own condition, or branches on a lane's own value; or when its group is not whole console waves. The form needs
/// 32-lane hardware waves of consecutive threads: on any other width its groups end without output. The idea of one thread
/// running two console lanes follows ProjectLeonida/mandy's paired lanes (GPL-3.0); the code is our own.
/// </summary>
internal sealed partial class PairedLanes
{
    /// <summary>The first line of a paired program (the loader names its form by it).</summary>
    public const string Marker = TranslationOptions.PairedLanesComment + "two console lanes per thread";

    private const int ConsoleWave = 64;
    private const int LanesPerThread = 2;
    private const int BraceAndSpace = 2;
    private const string Twin = "_h";
    private const string Index = "in_gi";
    private const string UpperIndex = "gi_h";
    private const string Include = "#include \"rdna_prelude.hlsli\"";
    private const string Allocation = "if (WaveIsFirstLane()) { g_ms_nv";
    private const string TwinInputs = "LANE";

    private static readonly string[] Helpers =
    [
        "static uint g_pr_l;   // the hardware lane: this thread runs console lanes g_pr_l and g_pr_l + 32",
        "bool pr_any(bool a, bool b) { return WaveActiveAnyTrue(a || b); }",
        "uint2 pr_ballot(bool a, bool b) { return uint2(WaveActiveBitOr(a ? 1u << g_pr_l : 0u), WaveActiveBitOr(b ? 1u << g_pr_l : 0u)); }",
        "uint pr_first(uint a, uint b, bool ma, bool mb) {   // the first console lane with EXEC set; lane 0 if none",
        "    uint2 m = pr_ballot(ma, mb);",
        "    uint l = m.x != 0u ? firstbitlow(m.x) : m.y != 0u ? 32u + firstbitlow(m.y) : 0u;",
        "    return WaveActiveMax(l < 32u ? (g_pr_l == l ? a : 0u) : (g_pr_l == l - 32u ? b : 0u));",
        "}",
        "bool pr_bit(uint lo, uint hi, uint lane) { return ((lane < 32u ? lo >> lane : hi >> (lane - 32u)) & 1u) != 0u; }",
        "uint pr_count(bool a, bool b) { return WaveActiveCountBits(a) + WaveActiveCountBits(b); }",
        "uint pr_read(uint a, uint b, uint lane) { lane &= 63u; return WaveActiveMax(g_pr_l == (lane & 31u) ? (lane < 32u ? a : b) : 0u); }",
    ];

    private static readonly HashSet<string> Shared = ["groupshared uint g_ms_nv, g_ms_np, g_ms_alloc;", "groupshared uint g_ms_live[3];"];

    private readonly string[] _lines;
    private readonly int _start;
    private readonly HashSet<string> _lanes;
    private readonly List<string> _out = [];
    private string? _reason;

    private PairedLanes(string[] lines, int start, HashSet<string> lanes)
    {
        _lines = lines;
        _start = start;
        _lanes = lanes;
    }

    /// <summary>The paired form of <paramref name="native"/>, or null and why the program keeps the superstep form.</summary>
    public static (string? Hlsl, string? Reason) Rewrite(string native)
    {
        var lines = native.Split('\n');
        var start = Array.FindIndex(lines, line => line.Contains(" main(", StringComparison.Ordinal));
        var reason = Ineligible(native, lines, start);

        if (reason is not null)
        {
            return (null, reason);
        }

        var writer = new PairedLanes(lines, start, PerLane(lines, start));

        return writer.Write();
    }

    private static string? Ineligible(string native, string[] lines, int start)
    {
        var threads = ThreadsPattern().Match(native);

        if (!native.Contains("#define VW_EMULATE 1\n", StringComparison.Ordinal) || !native.Contains("#define VW_GROUP_LANES 1\n", StringComparison.Ordinal)
            || !native.Contains("#define VW_WAVE 64\n", StringComparison.Ordinal) || start < 0 || !lines[start].Contains("uint in_gi : SV_GroupIndex", StringComparison.Ordinal))
        {
            return "not the emulated form of a 64-lane mesh program";
        }

        if (!threads.Success || int.Parse(threads.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) % ConsoleWave != 0)
        {
            return "a group that is not whole console waves";
        }

        if (native.Contains("// wave exchanges", StringComparison.Ordinal) || native.Contains(TranslationOptions.FastWavesComment, StringComparison.Ordinal))
        {
            return "exchanges between hardware waves";
        }

        return Shapes(lines, start);
    }

    /// <summary>The first line the form does not take: shared memory, another lane's value, a hardware wave's own operation, an early return.</summary>
    private static string? Shapes(string[] lines, int start)
    {
        foreach (var line in lines)
        {
            var text = line.Trim();

            if (text.StartsWith("groupshared ", StringComparison.Ordinal) && !Shared.Contains(text))
            {
                return $"shares memory: {text}";
            }
        }

        foreach (var line in lines.Skip(start + 1))
        {
            var text = line.Trim();
            var other = OtherLanePattern().Match(text);

            if (other.Success && !(other.Value == "WaveIsFirstLane" && text.StartsWith(Allocation, StringComparison.Ordinal)))
            {
                return $"{other.Value}: {Cut(text)}";
            }

            if (ReturnPattern().IsMatch(text))
            {
                return $"returns early: {Cut(text)}";
            }
        }

        return null;
    }

    /// <summary>
    /// The per-lane names: the lane's own values and every name assigned from one, to a fixpoint; a wave operation's
    /// result is the console wave's, a scalar register stays one value.
    /// </summary>
    private static HashSet<string> PerLane(string[] lines, int start)
    {
        var lanes = new HashSet<string>(StringComparer.Ordinal);
        var body = lines.Skip(start + 1).ToList();

        foreach (var line in body)
        {
            foreach (Match name in NamePattern().Matches(line))
            {
                if (LanePattern().IsMatch(name.Value) || (name.Value == "x" && line.Contains("x.", StringComparison.Ordinal)))
                {
                    lanes.Add(name.Value);
                }
            }
        }

        var changed = true;

        while (changed)
        {
            changed = false;

            foreach (var line in body)
            {
                changed |= Spread(line, lanes);
            }
        }

        lanes.Remove(Index);

        return lanes;
    }

    private static bool Spread(string line, HashSet<string> lanes)
    {
        var assignment = AssignmentPattern().Match(line.Trim().TrimStart('{').Trim());

        if (!assignment.Success)
        {
            return false;
        }

        var target = assignment.Groups["target"].Value;

        if (lanes.Contains(target) || target is "pc" or "pc_resume" or "verts" or "tris" or "prims" || target.StartsWith("g_", StringComparison.Ordinal) || ScalarPattern().IsMatch(target))
        {
            return false;
        }

        var reads = WithoutWaves(assignment.Groups["guard"].Value + " " + assignment.Groups["value"].Value);
        var perLane = NamePattern().Matches(reads).Any(name => name.Value == TwinInputs || name.Value == Index || lanes.Contains(name.Value));

        if (perLane)
        {
            lanes.Add(target);
        }

        return perLane;
    }

    private (string? Hlsl, string? Reason) Write()
    {
        _out.Add(Marker);

        for (var index = 0; index < _lines.Length && _reason is null; index++)
        {
            index = Line(index);
        }

        if (_reason is not null)
        {
            return (null, _reason);
        }

        return (string.Join("\n", _out), null);
    }

    /// <summary>Writes line <paramref name="index"/> (or the block it opens); the last line it took.</summary>
    private int Line(int index)
    {
        var line = _lines[index];
        var text = line.Trim();

        if (index <= _start)
        {
            Header(index, line);

            return index;
        }

        if (Declaration(line) || Special(line, text))
        {
            return index;
        }

        var block = BlockPattern().Match(line);

        if (block.Success && !WavePattern().IsMatch(block.Groups["condition"].Value) && Touches(block.Groups["condition"].Value))
        {
            return PerLaneBlock(index, block.Groups["indent"].Value, text);
        }

        if (ControlPattern().IsMatch(text) && !GuardedPattern().IsMatch(text))
        {
            Control(line, text);

            return index;
        }

        Statement(line, text);

        return index;
    }

    private void Header(int index, string line)
    {
        if (index == _start)
        {
            _out.Add(line.Replace("uint in_gi : SV_GroupIndex", "uint in_t : SV_GroupIndex", StringComparison.Ordinal));
            _out.Add("  g_pr_l = in_t & 31u;");
            _out.Add($"  uint {Index} = (in_t >> 5) * 64u + g_pr_l, {UpperIndex} = {Index} + 32u;   // the console threads of the two lanes");
            _out.Add("  if (WaveGetLaneCount() != 32u) return;");

            return;
        }

        var threads = ThreadsPattern().Match(line);

        if (threads.Success)
        {
            var half = int.Parse(threads.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) / LanesPerThread;
            _out.Add(line.Replace(threads.Value, $"[numthreads({half}, 1, 1)]", StringComparison.Ordinal));

            return;
        }

        _out.Add(line);

        if (line.Trim() == Include)
        {
            _out.AddRange(Helpers);
        }
    }

    /// <summary>A declaration of several registers (the entry's): their twins follow.</summary>
    private bool Declaration(string line)
    {
        var declaration = DeclarationPattern().Match(line);

        if (!declaration.Success || !declaration.Groups["items"].Value.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        _out.Add(line);
        var twins = declaration.Groups["items"].Value.Split(", ").Where(item => _lanes.Contains(item.Split(" = ")[0].Trim())).Select(item => item.Replace(" = ", Twin + " = ", StringComparison.Ordinal)).ToList();

        if (twins.Count > 0)
        {
            _out.Add($"{declaration.Groups["indent"].Value}{declaration.Groups["type"].Value} {string.Join(", ", twins)};");
        }

        return true;
    }

    private bool Special(string line, string text)
    {
        if (text == "Exp x = (Exp)0;")
        {
            _out.Add(line);
            _out.Add(line.Replace("Exp x", "Exp x" + Twin, StringComparison.Ordinal));

            return true;
        }

        if (text.StartsWith("g_vw_lane = ", StringComparison.Ordinal))
        {
            _out.Add(line);

            return true;
        }

        if (text.StartsWith(Allocation, StringComparison.Ordinal))
        {
            // M0 is a scalar: the console wave's, the lower copy's.
            _out.Add(Rename(line, upper: false, keepIndex: false));

            return true;
        }

        return false;
    }

    /// <summary>
    /// A block on a lane's own condition: once per lane, when its body has no wave operation, barrier or jump (so each
    /// lane's run is its own); else not eligible.
    /// </summary>
    private int PerLaneBlock(int index, string indent, string text)
    {
        var end = index;
        var depth = 0;

        while (true)
        {
            depth += Braces(end, end);

            if (depth == 0)
            {
                break;
            }

            end++;
        }

        var block = _lines[index..(end + 1)];

        if (block.Skip(1).Any(ActsForTheWave))
        {
            _reason = $"branch on a lane's own value: {Cut(text)}";

            return end;
        }

        _out.AddRange(block.Select(line => Rename(line, upper: false, keepIndex: false)));
        _out.Add($"{indent}{{ uint {Index} = {UpperIndex};");
        _out.AddRange(block.Select(line => Rename(line, upper: true, keepIndex: true)));
        _out.Add($"{indent}}}");

        return end;
    }

    /// <summary>Whether a line of a per-lane block acts for the whole wave: a wave operation, a jump or barrier, a scalar register written.</summary>
    private static bool ActsForTheWave(string line)
    {
        var assignment = AssignmentPattern().Match(line.Trim());
        var scalar = assignment.Success && ScalarPattern().IsMatch(assignment.Groups["target"].Value);

        return scalar || CrossLanePattern().IsMatch(line) || JumpPattern().IsMatch(line) || OtherLanePattern().IsMatch(line);
    }

    private void Control(string line, string text)
    {
        if (Touches(text))
        {
            _reason = $"branch on a lane's own value: {Cut(text)}";

            return;
        }

        _out.Add(Waves(line, upper: false, keepIndex: false));
    }

    /// <summary>A statement: once when it touches no per-lane value, else for the lower lane and then the upper one.</summary>
    private void Statement(string line, string text)
    {
        var guarded = GuardedPattern().Match(text);

        if (guarded.Success && CrossLanePattern().IsMatch(text) && Touches(guarded.Groups["guard"].Value))
        {
            _reason = $"wave operation under a lane's own condition: {Cut(text)}";

            return;
        }

        if (PcPattern().IsMatch(text))
        {
            Control(line, text);

            return;
        }

        var indent = line[..(line.Length - line.TrimStart().Length)];
        var opens = text.StartsWith("{ ", StringComparison.Ordinal) && !text.EndsWith('}');
        var closes = text.EndsWith(" }", StringComparison.Ordinal) && !text.StartsWith('{') && !text.StartsWith("if (", StringComparison.Ordinal);
        var core = Core(indent, text, opens, closes);

        if (opens)
        {
            _out.Add(indent + "{");
        }

        Copies(core, indent);

        if (closes)
        {
            _out.Add(indent + "}");
        }
    }

    private static string Core(string indent, string text, bool opens, bool closes)
    {
        var core = text;

        if (opens)
        {
            core = core[BraceAndSpace..];
        }

        if (closes)
        {
            core = core[..^BraceAndSpace];
        }

        return indent + core;
    }

    private void Copies(string core, string indent)
    {
        var assignment = AssignmentPattern().Match(core.Trim());
        var scalar = ResourcePattern().IsMatch(core) || (assignment.Success && assignment.Groups["guard"].Length == 0 && ScalarPattern().IsMatch(assignment.Groups["target"].Value));

        if (!Touches(core) || scalar)
        {
            _out.Add(Waves(core, upper: false, keepIndex: false));

            return;
        }

        _out.Add(Waves(core, upper: false, keepIndex: false));

        if (OutputPattern().IsMatch(core))
        {
            _out.Add($"{indent}{{ uint {Index} = {UpperIndex}; {Waves(core, upper: true, keepIndex: true).Trim()} }}");

            return;
        }

        _out.Add(Waves(core, upper: true, keepIndex: false));
    }

    private bool Touches(string text)
    {
        return text.Contains("lane_bit(", StringComparison.Ordinal) || text.Contains("vw_lane(", StringComparison.Ordinal)
            || NamePattern().Matches(WithoutWaves(text)).Any(name => name.Value == Index || _lanes.Contains(name.Value));
    }

    /// <summary><paramref name="text"/> for one lane with its wave operations over both lanes.</summary>
    private string Waves(string text, bool upper, bool keepIndex)
    {
        var result = new StringBuilder();
        var at = 0;

        for (var call = WavePattern().Match(text); call.Success; call = WavePattern().Match(text, at))
        {
            var end = Close(text, call.Index + call.Length - 1);
            var arguments = Arguments(text[(call.Index + call.Length)..(end - 1)]);
            result.Append(Rename(text[at..call.Index], upper, keepIndex));
            result.Append(Pair(call.Groups["name"].Value, arguments, upper));
            at = end;
        }

        return result.Append(Rename(text[at..], upper, keepIndex)).ToString();
    }

    private string Pair(string name, List<string> arguments, bool upper)
    {
        var lower = arguments.Select(argument => Rename(argument, upper: false, keepIndex: false)).ToList();
        var twins = arguments.Select(argument => Rename(argument, upper: true, keepIndex: false)).ToList();

        return name switch
        {
            "vw_any" => $"pr_any({lower[0]}, {twins[0]})",
            "vw_ballot" => $"pr_ballot({lower[0]}, {twins[0]})",
            "readfirstlane" => $"pr_first({lower[0]}, {twins[0]}, {lower[1]}, {twins[1]})",
            "vw_count" => $"pr_count({lower[0]}, {twins[0]})",
            "vw_read" => Read(lower, twins),
            "vw_lane" => Lane(upper),
            _ => Bit(arguments, upper),
        };
    }

    /// <summary>A read of one console lane: its number must be the console wave's (a scalar), else not eligible.</summary>
    private string Read(List<string> lower, List<string> twins)
    {
        if (lower[1] != twins[1] || WavePattern().IsMatch(lower[1]))
        {
            _reason ??= $"vw_read of a lane each lane picks: {Cut(lower[1])}";
        }

        return $"pr_read({lower[0]}, {twins[0]}, {lower[1]})";
    }

    /// <summary>The console lane of this copy: the thread's hardware lane, or that plus 32.</summary>
    private static string Lane(bool upper)
    {
        var lane = upper ? "(g_pr_l + 32u)" : "g_pr_l";

        return lane;
    }

    private string Bit(List<string> arguments, bool upper)
    {
        var lane = upper ? "g_pr_l + 32u" : "g_pr_l";

        return $"pr_bit({Rename(arguments[0], upper, false)}, {Rename(arguments[1], upper, false)}, {lane})";
    }

    private string Rename(string text, bool upper, bool keepIndex)
    {
        return NamePattern().Replace(text, name =>
        {
            if (name.Value == Index && upper && !keepIndex)
            {
                return UpperIndex;
            }

            if (upper && _lanes.Contains(name.Value))
            {
                return name.Value + Twin;
            }

            return name.Value;
        });
    }

    /// <summary><paramref name="text"/> with every wave operation replaced by a stand-in (lane_bit reads a lane's own bit).</summary>
    private static string WithoutWaves(string text)
    {
        var result = new StringBuilder();
        var at = 0;

        for (var call = WavePattern().Match(text); call.Success; call = WavePattern().Match(text, at))
        {
            var end = Close(text, call.Index + call.Length - 1);
            var stand = call.Groups["name"].Value is "lane_bit" or "vw_lane" ? TwinInputs : "0";
            result.Append(text[at..call.Index]).Append(stand);
            at = end;
        }

        return result.Append(text[at..]).ToString();
    }

    /// <summary>The braces lines <paramref name="from"/> to <paramref name="to"/> open, less those they close.</summary>
    private int Braces(int from, int to)
    {
        var count = 0;

        for (var index = from; index <= to; index++)
        {
            count += _lines[index].Count(c => c == '{') - _lines[index].Count(c => c == '}');
        }

        return count;
    }

    /// <summary>The index after the parenthesis that closes the one at <paramref name="open"/>.</summary>
    private static int Close(string text, int open)
    {
        var depth = 0;

        for (var index = open; index < text.Length; index++)
        {
            depth += Nesting(text[index]);

            if (depth == 0)
            {
                return index + 1;
            }
        }

        throw new UnsupportedProgramException($"unbalanced call: {Cut(text)}");
    }

    private static List<string> Arguments(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var from = 0;

        for (var index = 0; index < text.Length; index++)
        {
            depth += Nesting(text[index]);

            if (text[index] == ',' && depth == 0)
            {
                parts.Add(text[from..index].Trim());
                from = index + 1;
            }
        }

        parts.Add(text[from..].Trim());

        return parts;
    }

    /// <summary>+1 for an opening parenthesis, -1 for a closing one.</summary>
    private static int Nesting(char c)
    {
        if (c == '(')
        {
            return 1;
        }

        if (c == ')')
        {
            return -1;
        }

        return 0;
    }

    private static string Cut(string text)
    {
        const int Shown = 100;

        if (text.Length <= Shown)
        {
            return text;
        }

        return text[..Shown];
    }

    [GeneratedRegex(@"\[numthreads\((?<n>\d+), 1, 1\)\]")]
    private static partial Regex ThreadsPattern();

    [GeneratedRegex(@"\b(?:vw_(?!any\b|ballot\b|count\b|lane\b|read\b)\w+|Wave\w+|Quad\w+|quad_perm|readlane)\b")]
    private static partial Regex OtherLanePattern();

    [GeneratedRegex(@"(?:^|[;{]\s*)return\b")]
    private static partial Regex ReturnPattern();

    [GeneratedRegex(@"(?<![\w.])[A-Za-z_]\w*(?!\w)")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^(?:v\d+|active|_old|m_\w+|in_gi)$")]
    private static partial Regex LanePattern();

    [GeneratedRegex(@"^s(?:\d+|_\w+)$")]
    private static partial Regex ScalarPattern();

    [GeneratedRegex(@"^(?:if \((?<guard>.*?)\) )?(?:(?:uint|int|float|bool|uint2|uint3|uint4|float2|float3|float4)\s+)?(?<target>[A-Za-z_]\w*)(?:\.\w+|\[[^\]]*\])?\s*[-+*/|&^]?=(?!=)\s*(?<value>.*?);\s*\}?\s*$")]
    private static partial Regex AssignmentPattern();

    [GeneratedRegex(@"\b(?<name>vw_any|vw_ballot|vw_count|vw_read|readfirstlane|lane_bit|vw_lane)\(")]
    private static partial Regex WavePattern();

    // The operations that read other lanes of the console wave (lane_bit and vw_lane are a lane's own).
    [GeneratedRegex(@"\b(?:vw_any|vw_ballot|vw_count|vw_read|readfirstlane)\(")]
    private static partial Regex CrossLanePattern();

    [GeneratedRegex(@"^(?<indent>\s*)(?:\} else )?if \((?<condition>.*)\) \{$")]
    private static partial Regex BlockPattern();

    [GeneratedRegex(@"^(?:\[loop\]\s*)?(?:if|else|for|while|switch|case|default|break;|continue;)\b|^\}")]
    private static partial Regex ControlPattern();

    [GeneratedRegex(@"^if \((?<guard>.*?)\) (?:[^{].*;|\{ .*\})$")]
    private static partial Regex GuardedPattern();

    [GeneratedRegex(@"^(?:pc|pc_resume) = |\bpc = PC_YIELD")]
    private static partial Regex PcPattern();

    [GeneratedRegex(@"^(?<indent>\s*)(?<type>uint|bool|int|float) (?<items>(?:[A-Za-z_]\w* = [^,;]+, )*[A-Za-z_]\w* = [^,;]+);\s*$")]
    private static partial Regex DeclarationPattern();

    [GeneratedRegex(@"^\s*(?:RW)?(?:Texture\w*|Buffer|ByteAddressBuffer|StructuredBuffer|SamplerState|SamplerComparisonState|RaytracingAccelerationStructure)\b")]
    private static partial Regex ResourcePattern();

    [GeneratedRegex(@"\b(?:break|continue|return|GroupMemoryBarrier\w*|AllMemoryBarrier\w*)\b|\bpc(?:_resume)? = ")]
    private static partial Regex JumpPattern();

    [GeneratedRegex(@"\b(?:verts|tris|prims)\[in_gi\]")]
    private static partial Regex OutputPattern();
}
