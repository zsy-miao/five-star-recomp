// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;
using FiveStar.Shaders.Translation.Core;

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>
/// Waterfall loops run once per lane's own value. A console program that holds a descriptor in VGPRs walks the distinct
/// values: the first lane's value (<c>readfirstlane</c>), the lanes holding it run the body with it as a scalar, then
/// the others, until none is left. Each lane ends with the body run on its own value, whichever lanes the wave holds,
/// so a narrower hardware wave gives the console's per-lane results; but the window analysis sees a readfirstlane of a
/// per-lane value and keeps the whole console wave (MSNC_VS_LinearDepthSkin: about 0.6 ms a DispatchMesh in the
/// superstep form on 32-lane hardware). Rewritten, the block runs its body once with each scalar the loop derived from
/// the first lane held per lane instead (<c>_wf_sN</c>, a temporary the analysis reads as a lane value), descriptor heap
/// indexes built from them non-uniform, and the masks and exit as the loop leaves them. Two shapes: one dword compared
/// into <c>active</c> and the pending lanes in a saved mask (<c>active = m &amp;&amp; !active</c>), or several compared into
/// masks with the pending lanes in <c>_old</c> (<c>active = active != m</c>); the masks' integer copies and the SCC writes
/// of s_and_saveexec go with them (046d1655 has nine such loops). A loop is left as it is when its body holds
/// another wave operation, a yield, an export, a shared access, an unguarded vector write or a mask write, or when a
/// renamed scalar or a match mask is read after it.
/// </summary>
internal static partial class WaterfallLoops
{
    private const string LoopCondition = "vw_any(active)";
    private const string Scc = "scc";
    private const int NarrowLines = 3;
    private const int ShadowLines = 2;
    /// <summary>The start of every per-lane temporary this pass makes; each block adds its address (<c>_wf1b8_s0</c>).</summary>
    private const string Prefix = "_wf";

    /// <summary>Rewrites the waterfall loops of <paramref name="blocks"/> in place; how many.</summary>
    public static int Rewrite(List<CodeBlock> blocks)
    {
        var rewritten = 0;

        for (var index = 0; index < blocks.Count; index++)
        {
            var loop = Recognize(blocks, index);

            if (loop is null || !Dead(blocks, loop))
            {
                continue;
            }

            blocks[index] = Rewritten(blocks[index], loop);
            rewritten++;
        }

        return rewritten;
    }

    /// <summary>
    /// The addresses of the blocks <see cref="Rewrite"/> would rewrite: their readfirstlanes take no first-lane exchange
    /// (an exchange there breaks the loop's shape).
    /// </summary>
    public static HashSet<long> Loops(List<CodeBlock> blocks)
    {
        return Enumerable.Range(0, blocks.Count)
            .Where(index => Recognize(blocks, index) is Waterfall loop && Dead(blocks, loop))
            .Select(index => (long)blocks[index].Address)
            .ToHashSet();
    }

    /// <summary>The waterfall loop of block <paramref name="index"/>, or null when it is none this pass can rewrite.</summary>
    private static Waterfall? Recognize(List<CodeBlock> blocks, int index)
    {
        var block = blocks[index];
        var exit = block.Exit;

        if (exit.Kind != BlockExitKind.Conditional || exit.Condition != LoopCondition || exit.Target != block.Address
            || exit.Next is not long next || block.Lines.Count == 0 || !block.Lines[^1].Contains("pc = ", StringComparison.Ordinal))
        {
            return null;
        }

        var lines = Lines(block);
        var scc = lines.Count < block.Lines.Count - 1;
        var firsts = Firsts(lines);

        if (firsts.Count == 0)
        {
            return null;
        }

        var match = Match(lines, firsts);
        var end = match is null ? null : End(lines, match);

        if (match is null || end is null || (end.Pending is not null && !Saved(blocks, block.Address, end.Pending)))
        {
            return null;
        }

        var body = lines.Skip(match.End).Take(end.Start - match.End).ToList();
        var renamed = Renamed(body, firsts);

        if (renamed is null)
        {
            return null;
        }

        return new Waterfall(firsts, match, end, body, renamed, next, scc);
    }

    /// <summary>
    /// The block's lines before its branch, and before the <c>scc = vw_any(active);</c> of an s_and_saveexec or
    /// s_xor of EXEC that sets SCC (false when the loop is left: the rewritten block sets it so).
    /// </summary>
    private static List<string> Lines(CodeBlock block)
    {
        var lines = block.Lines.Take(block.Lines.Count - 1).ToList();

        if (lines.Count > 0 && SccPattern().IsMatch(lines[^1]))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    /// <summary>The leading <c>sN = readfirstlane(vM, active);</c> lines: scalar and the vector it reads.</summary>
    private static List<(string Scalar, string Vector)> Firsts(List<string> lines)
    {
        var firsts = new List<(string Scalar, string Vector)>();

        foreach (var line in lines)
        {
            var first = FirstPattern().Match(line);

            if (!first.Success)
            {
                break;
            }

            firsts.Add((first.Groups["s"].Value, first.Groups["v"].Value));
        }

        return firsts;
    }

    /// <summary>
    /// The lines after the readfirstlanes that leave only the lanes whose vectors equal the scalars active: one line
    /// <c>active = active &amp;&amp; (s == v);</c>, or compares into masks and <c>{ bool _old = active; active = m &amp;&amp; _old; m = _old; }</c>.
    /// </summary>
    private static MatchSection? Match(List<string> lines, List<(string Scalar, string Vector)> firsts)
    {
        var start = firsts.Count;
        var wanted = firsts.Select(first => $"{first.Scalar}={first.Vector}").ToHashSet(StringComparer.Ordinal);
        var single = SingleMatchPattern().Match(lines.ElementAtOrDefault(start) ?? string.Empty);

        if (single.Success)
        {
            return Single(single.Groups["cond"].Value, wanted, start);
        }

        var masks = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var shadows = new List<string>();

        for (var index = start; index < lines.Count; index++)
        {
            // The narrowing block statement is one line or one per statement (as ControlFlowTranslator emits it).
            var span = Math.Min(NarrowLines, lines.Count - index);
            var narrow = NarrowPattern().Match(Collapse(lines[index]));

            if (!narrow.Success && lines[index].TrimStart().StartsWith("{ bool _old", StringComparison.Ordinal))
            {
                narrow = NarrowPattern().Match(Collapse(string.Join(" ", lines.Skip(index).Take(span))));
                index += span - 1;
            }

            if (narrow.Success)
            {
                return Compound(narrow, masks, wanted, lines, index, shadows);
            }

            if (!MaskStep(lines[index], masks) && Shadowed(lines, index, masks, shadows) == index)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// The index past the lines from <paramref name="index"/> that copy a mask of the match into the integer registers
    /// that also hold it (<c>uint _t = vw_ballot(m).y; s7 = _t;</c>, OperandAccess.ShadowInteger) or set SCC from it, their
    /// names added to <paramref name="shadows"/>: the copies go with the match, so those registers must be dead after the
    /// loop too.
    /// </summary>
    private static int Shadowed(List<string> lines, int index, Dictionary<string, HashSet<string>> masks, List<string> shadows)
    {
        for (; index < lines.Count; index++)
        {
            var ballot = ShadowBallotPattern().Match(lines[index]);
            var copy = ShadowCopyPattern().Match(lines[index]);
            var any = MaskSccPattern().Match(lines[index]);

            if (ballot.Success && masks.ContainsKey(ballot.Groups["m"].Value))
            {
                shadows.Add(ballot.Groups["t"].Value);
            }
            else if ((any.Success && masks.ContainsKey(any.Groups["m"].Value)) || SccPattern().IsMatch(lines[index]))
            {
                shadows.Add(Scc);
            }
            else if (copy.Success && shadows.Contains(copy.Groups["t"].Value))
            {
                shadows.Add(copy.Groups["s"].Value);
            }
            else
            {
                break;
            }
        }

        return index;
    }

    /// <summary>The single-line match when it compares every readfirstlane's scalar with its vector.</summary>
    private static MatchSection? Single(string condition, HashSet<string> wanted, int start)
    {
        if (!Pairs(condition).SetEquals(wanted))
        {
            return null;
        }

        return new MatchSection(start + 1, null, []);
    }

    /// <summary>The compound match when the mask it narrows <c>active</c> to compares every pair and also takes the pending lanes.</summary>
    private static MatchSection? Compound(Match narrow, Dictionary<string, HashSet<string>> masks, HashSet<string> wanted, List<string> lines, int index, List<string> shadows)
    {
        var mask = narrow.Groups["m"].Value;
        var pending = narrow.Groups["m2"].Value;

        if (!masks.TryGetValue(mask, out var pairs) || !pairs.SetEquals(wanted))
        {
            return null;
        }

        // The pending lanes may go to another mask (s_and_saveexec into other SGPRs than the compare's).
        masks.TryAdd(pending, []);
        var end = Shadowed(lines, index + 1, masks, shadows);

        return new MatchSection(end, pending, [.. masks.Keys, .. shadows.Where(name => !WindowNames.IsTemporary(name))]);
    }

    /// <summary>One mask line of the compound match: <c>m = active &amp;&amp; (compare);</c> or <c>m = a &amp;&amp; b;</c>; false for any other line.</summary>
    private static bool MaskStep(string line, Dictionary<string, HashSet<string>> masks)
    {
        var compare = CompareMaskPattern().Match(line);

        if (compare.Success)
        {
            masks[compare.Groups["m"].Value] = Pairs(compare.Groups["cond"].Value);

            return true;
        }

        var both = AndMaskPattern().Match(line);

        if (!both.Success || !masks.TryGetValue(both.Groups["a"].Value, out var a) || !masks.TryGetValue(both.Groups["b"].Value, out var b))
        {
            return false;
        }

        masks[both.Groups["m"].Value] = [.. a, .. b];

        return true;
    }

    /// <summary>The scalar=vector pairs a compare expression tests for equality (32-bit, or 64-bit pairs of dwords).</summary>
    private static HashSet<string> Pairs(string condition)
    {
        var pairs = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match wide in WideComparePattern().Matches(condition))
        {
            pairs.Add($"{wide.Groups["slo"].Value}={wide.Groups["vlo"].Value}");
            pairs.Add($"{wide.Groups["shi"].Value}={wide.Groups["vhi"].Value}");
        }

        foreach (Match narrow in NarrowComparePattern().Matches(condition))
        {
            pairs.Add($"{narrow.Groups["s"].Value}={narrow.Groups["v"].Value}");
        }

        return pairs;
    }

    /// <summary>The lines that drop the lanes just run: <c>active = m &amp;&amp; !active; m = active;</c> (pending lanes in m) or <c>active = active != m;</c>.</summary>
    private static EndSection? End(List<string> lines, MatchSection match)
    {
        var shadows = new List<string>();
        var copied = new HashSet<string>(StringComparer.Ordinal);
        var last = lines.Count - 1;

        // The integer copies of a mask the end writes (uint _t = vw_ballot(m).y; s47 = _t;).
        while (last >= 1)
        {
            var copy = ShadowCopyPattern().Match(lines[last]);
            var ballot = ShadowBallotPattern().Match(lines[last - 1]);

            if (!copy.Success || !ballot.Success || ballot.Groups["t"].Value != copy.Groups["t"].Value)
            {
                break;
            }

            shadows.Add(copy.Groups["s"].Value);
            copied.Add(ballot.Groups["m"].Value);
            last -= ShadowLines;
        }

        if (match.Mask is not null)
        {
            var toggled = ToggleEndPattern().Match(lines.ElementAtOrDefault(last) ?? string.Empty);

            if (!toggled.Success || toggled.Groups["m"].Value != match.Mask)
            {
                return null;
            }

            return new EndSection(last, null, shadows);
        }

        var pending = PendingEndPattern().Match(lines.ElementAtOrDefault(last - 1) ?? string.Empty);
        var saved = SavedPattern().Match(lines.ElementAtOrDefault(last) ?? string.Empty);

        // The pending mask is false when the loop is left, and so are its copies (the rewritten block zeroes them).
        if (!pending.Success || !saved.Success || pending.Groups["m"].Value != saved.Groups["m"].Value
            || copied.Any(mask => mask != pending.Groups["m"].Value))
        {
            return null;
        }

        return new EndSection(last - 1, pending.Groups["m"].Value, shadows);
    }

    /// <summary>
    /// Whether the pending mask equals <c>active</c> on entry: the loop's one other predecessor writes <c>m = active;</c>
    /// after its last write of <c>active</c> and of the mask.
    /// </summary>
    private static bool Saved(List<CodeBlock> blocks, int loop, string mask)
    {
        var entries = blocks.Where(block => block.Address != loop && (block.Exit.Target == loop || block.Exit.Next == loop)).ToList();

        if (entries.Count != 1)
        {
            return false;
        }

        var statements = entries[0].Lines.SelectMany(line => line.Split('\n')).Select(WindowStatement.Parse);
        var last = statements.LastOrDefault(statement => Writes(statement).Any(name => name == WindowNames.Active || name == mask));

        return last is not null && last.Kind == StatementKind.Assign && last.Target == mask && last.Value == WindowNames.Active;
    }

    /// <summary>
    /// The scalars of the body that carry the first lane's values (the readfirstlanes' and those computed from them),
    /// or null when the body holds anything a single pass could not keep.
    /// </summary>
    private static HashSet<string>? Renamed(List<string> body, List<(string Scalar, string Vector)> firsts)
    {
        var tainted = firsts.Select(first => first.Scalar).ToHashSet(StringComparer.Ordinal);
        var vectors = firsts.Select(first => first.Vector).ToHashSet(StringComparer.Ordinal);

        foreach (var statement in body.SelectMany(line => line.Split('\n')).Select(WindowStatement.Parse))
        {
            var writes = Writes(statement);

            if (!Allowed(statement, writes, vectors))
            {
                return null;
            }

            if (statement.Reads.Any(tainted.Contains))
            {
                tainted.UnionWith(writes.Where(name => ScalarPattern().IsMatch(name) || WindowNames.IsTemporary(name)));
            }
        }

        return tainted.Where(name => ScalarPattern().IsMatch(name)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Whether a body statement keeps its meaning when every lane runs it once with its own value.</summary>
    private static bool Allowed(WindowStatement statement, IReadOnlyList<string> writes, HashSet<string> vectors)
    {
        if (statement.Kind == StatementKind.Control || statement.IsBarrier || statement.IsExport || statement.IsAllocation || statement.IsShared
            || statement.Calls.Any(WindowNames.IsWindowFunction))
        {
            return false;
        }

        foreach (var name in writes)
        {
            var scalar = ScalarPattern().IsMatch(name) || WindowNames.IsTemporary(name);
            var vector = VectorPattern().IsMatch(name) && statement.IsGuarded && !vectors.Contains(name);

            if (!scalar && !vector)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether no renamed scalar and no mask of the match is read after the loop before it is written again (backward
    /// liveness over the blocks; the scalars' last values are a window's, not the console's).
    /// </summary>
    private static bool Dead(List<CodeBlock> blocks, Waterfall loop)
    {
        List<string> zeroed = loop.End.Pending is null ? [] : loop.End.Shadows;
        var watched = loop.Renamed.Concat(loop.Match.Masks).Concat(loop.End.Shadows.Except(zeroed)).ToHashSet(StringComparer.Ordinal);

        if (loop.Scc)
        {
            // The loop's last line sets SCC (false on leaving), as the rewritten block does.
            watched.Remove(Scc);
        }

        var live = new Liveness(blocks, watched);

        return !live.In((int)loop.Next).Overlaps(watched);
    }

    /// <summary>The block run once: per-lane scalars, the body renamed, the masks as the loop leaves them, a jump on.</summary>
    private static CodeBlock Rewritten(CodeBlock block, Waterfall loop)
    {
        var lines = new List<string>();
        var prefix = $"{Prefix}{block.Address:x}_";

        foreach (var (scalar, vector) in loop.Firsts)
        {
            lines.Add($"  uint {prefix}{scalar} = {vector};");
        }

        foreach (var scalar in loop.Renamed.Where(name => loop.Firsts.All(first => first.Scalar != name)).Order(StringComparer.Ordinal))
        {
            lines.Add($"  uint {prefix}{scalar} = 0u;");
        }

        lines.AddRange(loop.Body.Select(line => NonUniform(Rename(line, loop.Renamed, prefix))));
        lines.Add($"  {WindowNames.Active} = false;");

        if (loop.End.Pending is not null)
        {
            lines.Add($"  {loop.End.Pending} = false;");
            lines.AddRange(loop.End.Shadows.Select(shadow => $"  {shadow} = 0u;"));
        }

        if (loop.Scc)
        {
            lines.Add("  scc = false;");
        }

        lines.Add($"  pc = {Hlsl.Hex(loop.Next)};");

        return block with { Lines = lines, Exit = new BlockExit(BlockExitKind.Jump, loop.Next, null, null) };
    }

    private static string Rename(string line, HashSet<string> renamed, string prefix)
    {
        return NamePattern().Replace(line, name => RenamedName(name.Value, renamed, prefix));
    }

    private static string RenamedName(string name, HashSet<string> renamed, string prefix)
    {
        if (!renamed.Contains(name))
        {
            return name;
        }

        return prefix + name;
    }

    /// <summary>A descriptor heap index built from a per-lane scalar, made non-uniform.</summary>
    private static string NonUniform(string line)
    {
        return HeapPattern().Replace(line, NonUniformIndex);
    }

    private static string NonUniformIndex(Match heap)
    {
        var index = heap.Groups["index"].Value;

        if (!index.Contains(Prefix, StringComparison.Ordinal))
        {
            return heap.Value;
        }

        return $"{heap.Groups["heap"].Value}[NonUniformResourceIndex({index})]";
    }

    /// <summary>The variables a statement writes.</summary>
    internal static IReadOnlyList<string> Writes(WindowStatement statement)
    {
        if (statement.Kind is StatementKind.Assign or StatementKind.Guarded)
        {
            return [statement.Target];
        }

        return [.. statement.Assigned, .. statement.Parts.SelectMany(Writes)];
    }

    /// <summary>Text on one line: a compound statement's lines joined, its spacing collapsed.</summary>
    private static string Collapse(string text)
    {
        return SpacePattern().Replace(text.Replace('\n', ' '), " ").Trim();
    }

    [GeneratedRegex(@"^\s*(?<s>s\d+) = readfirstlane\((?<v>v\d+), active\);\s*$")]
    private static partial Regex FirstPattern();

    [GeneratedRegex(@"^\s*active = active && \((?<cond>.+)\);\s*$")]
    private static partial Regex SingleMatchPattern();

    [GeneratedRegex(@"^\s*(?<m>m_\w+) = active && \((?<cond>.+)\);\s*$")]
    private static partial Regex CompareMaskPattern();

    [GeneratedRegex(@"^\s*(?<m>m_\w+) = (?<a>m_\w+) && (?<b>m_\w+);\s*$")]
    private static partial Regex AndMaskPattern();

    [GeneratedRegex(@"^\{ bool _old = active; active = (?<m>m_\w+) && _old; (?<m2>m_\w+) = _old; \}$")]
    private static partial Regex NarrowPattern();

    [GeneratedRegex(@"\(uint64_t\)\(\(uint64_t\)(?<shi>s\d+) << 32 \| (?<slo>s\d+)\) == \(uint64_t\)\(\(uint64_t\)(?<vhi>v\d+) << 32 \| (?<vlo>v\d+)\)")]
    private static partial Regex WideComparePattern();

    [GeneratedRegex(@"(?<![\w)])(?<s>s\d+) == (?<v>v\d+)(?![\w(])")]
    private static partial Regex NarrowComparePattern();

    [GeneratedRegex(@"^\s*active = active != (?<m>m_\w+);\s*$")]
    private static partial Regex ToggleEndPattern();

    [GeneratedRegex(@"^\s*active = (?<m>m_\w+) && !active;\s*$")]
    private static partial Regex PendingEndPattern();

    [GeneratedRegex(@"^\s*(?<m>m_\w+) = active;\s*$")]
    private static partial Regex SavedPattern();

    [GeneratedRegex(@"^\s*uint (?<t>_t\d+) = vw_ballot\((?<m>m_\w+)\)\.[xy];\s*$")]
    private static partial Regex ShadowBallotPattern();

    [GeneratedRegex(@"^\s*(?<s>s\w+) = (?<t>_t\d+);\s*$")]
    private static partial Regex ShadowCopyPattern();

    [GeneratedRegex(@"^\s*scc = vw_any\((?<m>m_\w+)\);\s*$")]
    private static partial Regex MaskSccPattern();

    [GeneratedRegex(@"^\s*scc = vw_any\(active\);\s*$")]
    private static partial Regex SccPattern();

    [GeneratedRegex(@"^s\d+$")]
    private static partial Regex ScalarPattern();

    [GeneratedRegex(@"^v\d+$")]
    private static partial Regex VectorPattern();

    [GeneratedRegex(@"(?<![\w.])s\d+(?!\w)")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"(?<heap>ResourceDescriptorHeap|SamplerDescriptorHeap)\[(?<index>[^\[\]]+)\]")]
    private static partial Regex HeapPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();

    /// <summary>A recognised waterfall loop.</summary>
    private sealed record Waterfall(List<(string Scalar, string Vector)> Firsts, MatchSection Match, EndSection End, List<string> Body, HashSet<string> Renamed, long Next, bool Scc);

    /// <summary>Where the body starts, the mask holding the lanes run (compound shape) and every mask the match writes.</summary>
    private sealed record MatchSection(int End, string? Mask, List<string> Masks);

    /// <summary>Where the end lines start and the mask holding the pending lanes (single shape).</summary>
    private sealed record EndSection(int Start, string? Pending, List<string> Shadows);

    /// <summary>
    /// Which of the watched names each block may read before it writes them, over every path on from it (backward
    /// liveness to a fixed point). A guarded write keeps the inactive lanes' values, so it ends no name's life.
    /// </summary>
    private sealed class Liveness
    {
        private readonly Dictionary<int, HashSet<string>> _in = [];

        public Liveness(List<CodeBlock> blocks, HashSet<string> watched)
        {
            var gen = new Dictionary<int, HashSet<string>>();
            var kill = new Dictionary<int, HashSet<string>>();

            foreach (var block in blocks)
            {
                (gen[block.Address], kill[block.Address]) = Local(block, watched);
                _in[block.Address] = [.. gen[block.Address]];
            }

            for (var changed = true; changed;)
            {
                changed = false;

                foreach (var block in blocks)
                {
                    var live = Successors(block).Where(_in.ContainsKey).SelectMany(next => _in[next]).Except(kill[block.Address]);
                    var before = _in[block.Address].Count;
                    _in[block.Address].UnionWith(live);
                    changed |= _in[block.Address].Count != before;
                }
            }
        }

        /// <summary>The watched names live on entry to the block at <paramref name="address"/>.</summary>
        public HashSet<string> In(int address)
        {
            if (!_in.TryGetValue(address, out var live))
            {
                return [];
            }

            return live;
        }

        /// <summary>The watched names the block reads before writing (gen) and those it writes on every lane (kill).</summary>
        private static (HashSet<string> Gen, HashSet<string> Kill) Local(CodeBlock block, HashSet<string> watched)
        {
            var gen = new HashSet<string>(StringComparer.Ordinal);
            var kill = new HashSet<string>(StringComparer.Ordinal);

            foreach (var statement in block.Lines.SelectMany(line => line.Split('\n')).Select(WindowStatement.Parse))
            {
                gen.UnionWith(statement.Reads.Where(name => watched.Contains(name) && !kill.Contains(name)));

                if (statement.Kind != StatementKind.Guarded && !statement.IsGuarded)
                {
                    kill.UnionWith(Writes(statement).Where(watched.Contains));
                }
            }

            // The branch condition is read after every line.
            if (block.Exit.Condition is string condition)
            {
                gen.UnionWith(WindowStatement.Names(condition).Where(name => watched.Contains(name) && !kill.Contains(name)));
            }

            return (gen, kill);
        }

        private static IEnumerable<int> Successors(CodeBlock block)
        {
            return new[] { block.Exit.Target, block.Exit.Next }.OfType<long>().Select(address => (int)address);
        }
    }
}
