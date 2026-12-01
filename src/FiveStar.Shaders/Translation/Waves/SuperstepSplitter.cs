// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;
using FiveStar.Shaders.Translation.Core;

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>
/// Cuts a mesh program's blocks for the superstep form (rdna_superstep.hlsli): before each wave operation the block
/// deposits the operation's value and bit (<c>vw_ss_put</c>) and stops (<c>pc = PC_WAVE</c>); a new block resumes with the
/// operation replaced by its result. An LDS access becomes a step of its own (the windows of one console wave reach it
/// together and none runs past it before the others did it), and a group barrier inside a block a stop at PC_YIELD.
/// Temporaries a later part of a block reads move to function scope (<see cref="Hoisted"/>).
/// <para>
/// With <see cref="MemoryRuns"/> (compute programs) memory steps that follow each other take fewer rounds, with the
/// same results. A step that would begin where the last one ended is that step: two stops with nothing between them
/// order nothing more than one. LDS reads in a row are one step: reads of one console wave do not see each other, and
/// its writes before and after them are other steps. LDS stores in a row are one step when each lane that stores
/// holds a literal address (a register written with a constant under the same EXEC) and EXEC is not written between
/// them: every hardware wave of the console wave with a lane in EXEC then writes the same words in the same order, so
/// each word ends with a value of the last store that names it, as when each store is a step (a shader's zeroing of
/// its LDS by one lane, 800 stores in a row, was 1,600 rounds of the whole group).
/// </para>
/// </summary>
internal sealed partial class SuperstepSplitter
{
    // Synthetic block addresses, far above any program's code.
    private const int FirstAddress = 0x40000000;
    private const string WaveStop = "PC_WAVE";
    private const string ActiveName = "active";

    // Per thread: a comparison turns the runs off for its own translations only, while other tests translate beside it.
    [ThreadStatic]
    private static bool _plainMemorySteps;

    private readonly List<string> _hoisted = [];

    // The names that hold a literal on the lanes in EXEC (MemoryRuns).
    private readonly Dictionary<string, string> _literals = new(StringComparer.Ordinal);
    private int _next = FirstAddress;

    // The mask the last step deposited, while nothing it reads has been written since; null after any other step.
    private string? _deposited;

    // The memory step the last part is still in and the stop that opened the last part (MemoryRuns).
    private MemoryRun _run;
    private string? _opened;

    /// <summary>Off for comparisons, on this thread: every memory access is a step of its own between two stops.</summary>
    public static bool PlainMemorySteps
    {
        get => _plainMemorySteps;
        set => _plainMemorySteps = value;
    }

    /// <summary>Memory steps that follow each other share stops and LDS accesses of one kind share a step (see the class).</summary>
    public bool MemoryRuns { get; init; }

    /// <summary>Function-scope declarations of temporaries read across a cut.</summary>
    public IReadOnlyList<string> Hoisted => _hoisted;

    /// <summary>Whether a step deposits several readfirstlane values (rdna_superstep.hlsli's VW_SS_VALUES 4).</summary>
    public bool UsesValues { get; private set; }

    /// <summary>The values one step deposits for readfirstlanes of one mask.</summary>
    public const int FirstLaneValues = 4;

    /// <summary>The cut blocks; throws <see cref="UnsupportedProgramException"/> for a statement it cannot cut.</summary>
    public List<CodeBlock> Split(IReadOnlyList<CodeBlock> blocks)
    {
        var result = new List<CodeBlock>();

        foreach (var block in blocks)
        {
            result.AddRange(SplitBlock(block));
        }

        return result;
    }

    private List<CodeBlock> SplitBlock(CodeBlock block)
    {
        var parts = new List<(int Address, List<string> Lines)> { (block.Address, []) };

        // Other paths reach a block: no step's mask carries into it, and no memory step or literal either.
        _deposited = null;
        _run = MemoryRun.None;
        _opened = null;
        _literals.Clear();

        // A compound statement split over lines is one memory step: a step may not stop inside its braces. One with a
        // wave operation is cut line by line, as before.
        var statements = Statements(block.Lines);

        for (var index = 0; index < statements.Count; index++)
        {
            var statement = statements[index];
            var batch = FirstLanes(statements, index);

            if (batch.Count > 1)
            {
                CloseRun(parts);
                CutFirstLanes(parts, batch);
                batch.ForEach(match => Track(match.Value, MemoryRun.None));
                index += batch.Count - 1;

                continue;
            }

            if (WaveCallPattern().IsMatch(statement))
            {
                statement.Split('\n').ToList().ForEach(line => Cut(parts, line));
            }
            else
            {
                Cut(parts, statement);
            }
        }

        CloseRun(parts);
        Hoist(parts);
        var blocks = new List<CodeBlock>();

        for (var index = 0; index < parts.Count; index++)
        {
            var exit = block.Exit;

            if (index + 1 < parts.Count)
            {
                exit = new BlockExit(BlockExitKind.Yield, parts[index + 1].Address, null, null);
            }

            blocks.Add(new CodeBlock(parts[index].Address, parts[index].Lines, exit));
        }

        return blocks;
    }

    /// <summary>
    /// The readfirstlanes of one mask from <paramref name="index"/> on, up to <see cref="FirstLaneValues"/>, while none
    /// writes what a later one reads (a waterfall loop reads a descriptor's dwords this way).
    /// </summary>
    private static List<Match> FirstLanes(List<string> statements, int index)
    {
        var batch = new List<Match>();

        for (var next = index; next < statements.Count && batch.Count < FirstLaneValues; next++)
        {
            var match = FirstLanePattern().Match(statements[next]);

            if (!match.Success || (batch.Count > 0 && match.Groups["mask"].Value != batch[0].Groups["mask"].Value))
            {
                break;
            }

            var reads = new[] { match.Groups["value"].Value, match.Groups["mask"].Value };

            if (batch.Any(earlier => reads.Contains(earlier.Groups["target"].Value)))
            {
                break;
            }

            batch.Add(match);
        }

        return batch;
    }

    /// <summary>One step for several readfirstlanes of one mask: each thread deposits their values together.</summary>
    private void CutFirstLanes(List<(int Address, List<string> Lines)> parts, List<Match> batch)
    {
        var values = batch.Select(match => match.Groups["value"].Value).ToList();

        while (values.Count < FirstLaneValues)
        {
            values.Add("0u");
        }

        var mask = batch[0].Groups["mask"].Value;
        parts[^1].Lines.Add($"  vw_ss_put_values(uint4({string.Join(", ", values)}), {mask});");
        Stop(parts, "PC_WAVE");
        _deposited = mask;
        UsesValues = true;

        for (var index = 0; index < batch.Count; index++)
        {
            var line = $"  {batch[index].Groups["target"].Value} = vw_ss_first_value({index}u);";
            parts[^1].Lines.Add(line);
            Forget(line);
        }
    }

    /// <summary>The block's lines joined into statements whose braces balance.</summary>
    private static List<string> Statements(IReadOnlyList<string> lines)
    {
        var statements = new List<string>();
        var open = new List<string>();
        var depth = 0;

        foreach (var line in lines)
        {
            open.Add(line);
            depth += line.Count(character => character == '{') - line.Count(character => character == '}');

            if (depth <= 0)
            {
                statements.Add(string.Join("\n", open));
                open.Clear();
                depth = 0;
            }
        }

        if (open.Count > 0)
        {
            statements.Add(string.Join("\n", open));
        }

        return statements;
    }

    /// <summary>Appends a statement to the last part, first stopping where it needs a step.</summary>
    private void Cut(List<(int Address, List<string> Lines)> parts, string line)
    {
        var calls = WaveCallPattern().Matches(line);
        var shared = SharedPattern().IsMatch(line);

        if (calls.Count > 1 || (calls.Count > 0 && line.Contains('\n', StringComparison.Ordinal)) || ((calls.Count > 0 || shared) && LoopPattern().IsMatch(line)))
        {
            throw new UnsupportedProgramException($"superstep: cannot stop inside {line.Trim()}");
        }

        var kind = MemoryRun.None;

        if (shared)
        {
            kind = Kind(line);
        }

        // The literals a store's address reads are those before the line; what the line writes counts after it.
        Track(line, kind);

        if (line.Trim() == "GroupMemoryBarrierWithGroupSync();")
        {
            CloseRun(parts);
            Stop(parts, "PC_YIELD");

            return;
        }

        if (calls.Count == 1)
        {
            CloseRun(parts);
            CutOperation(parts, line, calls[0]);

            return;
        }

        if (shared)
        {
            CutMemory(parts, line, kind);

            return;
        }

        // A run ends where EXEC is written (the lanes of its later stores would be others) and before the block's exit:
        // the stop that closes it comes before the program counter moves on.
        if (_run != MemoryRun.None && (WritesActive(line) || WritesCounter(line)))
        {
            CloseRun(parts);
        }

        parts[^1].Lines.Add(line);
        Forget(line);
    }

    /// <summary>A wave operation: its deposit, a stop and its result, or the result alone where the last step took its mask.</summary>
    private void CutOperation(List<(int Address, List<string> Lines)> parts, string line, Match call)
    {
        var (deposit, replaced, bit) = Operation(line, call);

        if (bit is not null && bit == _deposited)
        {
            // The last step's mask is this one's: a ballot's .y after its .x, an any of the mask a ballot took.
            parts[^1].Lines.Add(replaced);
            Forget(line);

            return;
        }

        parts[^1].Lines.Add($"  {deposit};");
        Stop(parts, WaveStop);
        _deposited = bit;
        parts[^1].Lines.Add(replaced);
        Forget(line);
    }

    /// <summary>
    /// A memory access: a step of its own between two stops, or with <see cref="MemoryRuns"/> part of the step the
    /// last LDS access of its kind opened, and no stop before it where the last part only just began with one.
    /// </summary>
    private void CutMemory(List<(int Address, List<string> Lines)> parts, string line, MemoryRun kind)
    {
        if (!MemoryRuns || PlainMemorySteps)
        {
            Stop(parts, WaveStop);
            parts[^1].Lines.Add(line);
            Stop(parts, WaveStop);

            return;
        }

        if (kind != MemoryRun.Other && kind == _run)
        {
            parts[^1].Lines.Add(line);

            return;
        }

        CloseRun(parts);

        if (parts[^1].Lines.Count > 0 || _opened != WaveStop)
        {
            Stop(parts, WaveStop);
        }

        parts[^1].Lines.Add(line);

        if (kind == MemoryRun.Other)
        {
            Stop(parts, WaveStop);

            return;
        }

        _run = kind;
    }

    /// <summary>The stop that ends an open memory step.</summary>
    private void CloseRun(List<(int Address, List<string> Lines)> parts)
    {
        if (_run == MemoryRun.None)
        {
            return;
        }

        _run = MemoryRun.None;
        Stop(parts, WaveStop);
    }

    /// <summary>
    /// What a memory access may share its step with: other guarded LDS reads, other LDS stores to an address that is a
    /// literal on the lanes in EXEC, or nothing (atomics, buffer stores, any other shape).
    /// </summary>
    private MemoryRun Kind(string line)
    {
        if (line.Contains('\n', StringComparison.Ordinal))
        {
            return MemoryRun.Other;
        }

        if (LdsReadPattern().IsMatch(line))
        {
            return MemoryRun.Reads;
        }

        var store = LdsStorePattern().Match(line);

        if (store.Success && _literals.ContainsKey(store.Groups["base"].Value))
        {
            return MemoryRun.Stores;
        }

        return MemoryRun.Other;
    }

    /// <summary>
    /// Follows the names that hold a literal on the lanes in EXEC: a register written with one under EXEC, and a
    /// temporary copied from such a name, with or without an offset. A write to EXEC forgets them all (other lanes may be in it then); any other
    /// statement forgets the names it mentions, since it may write them.
    /// </summary>
    private void Track(string line, MemoryRun kind)
    {
        if (!MemoryRuns)
        {
            return;
        }

        if (WritesActive(line))
        {
            _literals.Clear();

            return;
        }

        var literal = LiteralPattern().Match(line);

        if (literal.Success)
        {
            _literals[literal.Groups["name"].Value] = literal.Groups["value"].Value;

            return;
        }

        var copy = CopyPattern().Match(line);

        if (copy.Success)
        {
            var name = copy.Groups["name"].Value;

            if (_literals.TryGetValue(copy.Groups["source"].Value, out var value))
            {
                _literals[name] = value;
            }
            else
            {
                _literals.Remove(name);
            }

            return;
        }

        if (kind == MemoryRun.Stores)
        {
            // The store reads its address and its value; it writes LDS only.
            return;
        }

        foreach (Match name in NamePattern().Matches(line))
        {
            _literals.Remove(name.Value);
        }
    }

    private static bool WritesActive(string line)
    {
        return AssignmentPattern().Matches(line).Any(write => write.Groups["name"].Value == ActiveName);
    }

    private static bool WritesCounter(string line)
    {
        return AssignmentPattern().Matches(line).Any(write => write.Groups["name"].Value is "pc" or "pc_resume");
    }

    /// <summary>Forgets the last step's mask when <paramref name="line"/> writes a name it reads.</summary>
    private void Forget(string line)
    {
        if (_deposited is null)
        {
            return;
        }

        foreach (Match write in AssignmentPattern().Matches(line))
        {
            if (Regex.IsMatch(_deposited, $@"(?<![.\w]){Regex.Escape(write.Groups["name"].Value)}\b"))
            {
                _deposited = null;

                return;
            }
        }
    }

    private void Stop(List<(int Address, List<string> Lines)> parts, string stop)
    {
        var address = _next;
        _next++;
        parts[^1].Lines.Add($"  pc_resume = {Hlsl.Hex(address)}; pc = {stop};");
        parts.Add((address, []));
        _deposited = null;
        _opened = stop;
    }

    /// <summary>
    /// The deposit of a wave operation, the statement with the operation replaced by its result, and the mask whose
    /// ballot the step leaves readable (null for a lane read, and for readfirstlane, whose value a later one may not share).
    /// </summary>
    private static (string Deposit, string Replaced, string? Bit) Operation(string line, Match call)
    {
        var open = call.Index + call.Length;
        var close = Closing(line, open - 1);
        var arguments = TopLevelArguments(line[open..close]);
        var name = call.Groups[1].Value;
        var (deposit, result) = name switch
        {
            "vw_read" => ($"vw_ss_put({arguments[0]}, false, {arguments[1]})", "vw_ss_read()"),
            "readfirstlane" => ($"vw_ss_put({arguments[0]}, {arguments[1]}, 0u)", "vw_ss_first()"),
            "vw_any" => ($"vw_ss_put(0u, {arguments[0]}, 0u)", "vw_ss_any()"),
            "vw_count" => ($"vw_ss_put(0u, {arguments[0]}, 0u)", "vw_ss_count()"),
            _ => ($"vw_ss_put(0u, {arguments[0]}, 0u)", "vw_ss_ballot()"),
        };
        string? bit = null;

        if (name is "vw_any" or "vw_count" or "vw_ballot")
        {
            bit = Unparenthesized(arguments[0]);
        }

        return (deposit, line[..call.Index] + result + line[(close + 1)..], bit);
    }

    private static string Unparenthesized(string text)
    {
        var trimmed = text.Trim();

        while (trimmed.Length > 1 && trimmed[0] == '(' && Closing(trimmed, 0) == trimmed.Length - 1)
        {
            trimmed = trimmed[1..^1].Trim();
        }

        return trimmed;
    }

    /// <summary>Moves temporaries declared before a cut and read after it to function scope.</summary>
    private void Hoist(List<(int Address, List<string> Lines)> parts)
    {
        for (var part = 0; part + 1 < parts.Count; part++)
        {
            var later = string.Join("\n", parts.Skip(part + 1).SelectMany(next => next.Lines));
            var lines = parts[part].Lines;

            for (var index = 0; index < lines.Count; index++)
            {
                var declaration = DeclarationPattern().Match(lines[index]);

                if (!declaration.Success || !Regex.IsMatch(later, $@"\b{declaration.Groups["name"].Value}\b"))
                {
                    continue;
                }

                if (!ValueTypePattern().IsMatch(declaration.Groups["type"].Value))
                {
                    throw new UnsupportedProgramException($"superstep: {declaration.Groups["name"].Value} is read across a step");
                }

                _hoisted.Add($"  {declaration.Groups["type"].Value} {declaration.Groups["name"].Value};");
                lines[index] = "  " + lines[index].Trim()[(declaration.Groups["type"].Value.Length + 1)..];
            }
        }
    }

    private static List<string> TopLevelArguments(string text)
    {
        var arguments = new List<string>();
        var depth = 0;
        var start = 0;

        for (var index = 0; index < text.Length; index++)
        {
            depth += Depth(text[index]);

            if (depth == 0 && text[index] == ',')
            {
                arguments.Add(text[start..index].Trim());
                start = index + 1;
            }
        }

        arguments.Add(text[start..].Trim());

        return arguments;
    }

    private static int Closing(string text, int open)
    {
        var depth = 0;

        for (var index = open; index < text.Length; index++)
        {
            depth += Depth(text[index]);

            if (depth == 0)
            {
                return index;
            }
        }

        throw new UnsupportedProgramException($"superstep: unbalanced {text.Trim()}");
    }

    private static int Depth(char character)
    {
        if (character == '(')
        {
            return 1;
        }

        if (character == ')')
        {
            return -1;
        }

        return 0;
    }

    [GeneratedRegex(@"\b(vw_read|vw_ballot|vw_any|vw_count|readfirstlane)\(")]
    private static partial Regex WaveCallPattern();

    [GeneratedRegex(@"^\s*(?<target>[A-Za-z_]\w*) = readfirstlane\((?<value>[A-Za-z_]\w*), (?<mask>[A-Za-z_]\w*)\);\s*$")]
    private static partial Regex FirstLanePattern();

    [GeneratedRegex(@"(?<![.\w])(?<name>[A-Za-z_]\w*)\s*(?:\[[^\]]*\])?\s*(?:[-+*/&|^]|<<|>>)?=(?!=)")]
    private static partial Regex AssignmentPattern();

    [GeneratedRegex(@"\bg_lds\[|\b\w*(?:Store|Atomic|Interlocked)\w*\s*\(")]
    private static partial Regex SharedPattern();

    [GeneratedRegex(@"\b(?:for|while)\s*\(")]
    private static partial Regex LoopPattern();

    [GeneratedRegex(@"^\s*(?<type>[A-Za-z_]\w*(?:<[^>]*>)?)\s+(?<name>_\w+)\s*=")]
    private static partial Regex DeclarationPattern();

    [GeneratedRegex(@"^(?:u?int[234]?|float[234]?|bool|u?int64_t)$")]
    private static partial Regex ValueTypePattern();

    // if (active) v0 = g_lds[<address>]; and nothing else in the line.
    [GeneratedRegex(@"^\s*if \(active\) [A-Za-z_]\w* = g_lds\[[^;=]*\];\s*$")]
    private static partial Regex LdsReadPattern();

    // if (active) g_lds[((base + 8u) >> 2) + 0] = value; (or without the offset) and nothing else in the line.
    [GeneratedRegex(@"^\s*if \(active\) g_lds\[\((?:\((?<base>[A-Za-z_]\w*) \+ \d+u\)|(?<base>[A-Za-z_]\w*)) >> 2\) \+ \d+\] = [A-Za-z_]\w*;\s*$")]
    private static partial Regex LdsStorePattern();

    // v4 = select(active, (uint)(0xc00u), v4);
    [GeneratedRegex(@"^\s*(?<name>[A-Za-z_]\w*) = select\(active, \(uint\)\((?<value>0x[0-9a-fA-F]+u)\), \k<name>\);\s*$")]
    private static partial Regex LiteralPattern();

    // uint _t53 = v4; or uint _t26 = (v6 + 8u); an address, a literal where its register is one.
    [GeneratedRegex(@"^\s*(?:uint )?(?<name>_t\d+) = (?:(?<source>[A-Za-z_]\w*)|\((?<source>[A-Za-z_]\w*) \+ \d+u\));\s*$")]
    private static partial Regex CopyPattern();

    [GeneratedRegex(@"(?<![.\w])[A-Za-z_]\w*")]
    private static partial Regex NamePattern();

    /// <summary>The memory step the last part is in.</summary>
    private enum MemoryRun
    {
        None,
        Reads,
        Stores,
        Other,
    }
}
