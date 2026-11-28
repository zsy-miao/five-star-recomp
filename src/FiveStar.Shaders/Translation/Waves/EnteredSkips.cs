// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Disassembly;
using FiveStar.Shaders.Translation.Core;

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>
/// The skips (s_cbranch_execz, s_cbranch_execnz) a two-phase mesh program enters on every thread instead of exchanging
/// them (Waves.AnyLaneExchange). A skip only saves the console work: a console wave with an active lane runs the path,
/// and one without runs it too when the path, run with every lane inactive, leaves what is read at its join as it was.
/// Entered, the program is the console's without the skip, so every hardware wave of a console wave takes the same path
/// without a group barrier, and the window analysis then checks that program. Kept only where, with no lane active, the
/// path has no effect and writes nothing (scalars too) read after its join, the exchanges on it being met by every
/// window (<see cref="SkipRegion.ExchangesRun"/>), the path the skip takes changes nothing either, both before
/// GS_ALLOC_REQ, and the path does not lead back to the skip (a loop's exit test).
/// </summary>
internal static class EnteredSkips
{
    /// <summary>The sites among <paramref name="sites"/> that are skips on EXEC (s_cbranch_execz, s_cbranch_execnz).</summary>
    public static HashSet<long> Candidates(IEnumerable<long> sites, IReadOnlyList<Instruction> instructions)
    {
        var skips = instructions.Where(IsSkip).Select(instruction => (long)instruction.Address).ToHashSet();

        return [.. sites.Where(skips.Contains)];
    }

    /// <summary>Whether <paramref name="branch"/> (an any-lane site) is a skip on EXEC.</summary>
    public static bool IsSkip(long branch, IReadOnlyList<Instruction> instructions)
    {
        return instructions.Any(instruction => instruction.Address == branch && IsSkip(instruction));
    }

    /// <summary>
    /// Those of <paramref name="entered"/> that a console wave without an active lane may not enter:
    /// <paramref name="blocks"/> are the translation with them entered.
    /// </summary>
    public static HashSet<long> Refused(List<CodeBlock> blocks, IReadOnlyList<string> prologue, int threads, IReadOnlyList<Instruction> instructions, IReadOnlySet<long> entered)
    {
        if (entered.Count == 0)
        {
            return [];
        }

        var restored = Restored(blocks, instructions, entered, out var skips);
        var entries = new WindowAnalysis(restored, prologue, threads).EntryFacts();
        var graph = new WindowGraph(restored);
        var refused = entered.Where(branch => !skips.ContainsKey(branch)).ToHashSet();

        foreach (var (branch, block) in skips)
        {
            if (entries is null || !entries.TryGetValue(block.Address, out var entry) || !Enterable(graph, block, entry, threads))
            {
                refused.Add(branch);
            }
        }

        return refused;
    }

    private static bool IsSkip(Instruction instruction)
    {
        return instruction.Mnemonic is "s_cbranch_execz" or "s_cbranch_execnz";
    }

    /// <summary>Whether the skip ending <paramref name="block"/> may be entered by a console wave without active lanes.</summary>
    private static bool Enterable(WindowGraph graph, CodeBlock block, WindowState entry, int threads)
    {
        var state = entry.Clone();
        var transfer = new StatementTransfer(state, threads);

        foreach (var statement in block.Lines.SelectMany(line => line.Split('\n')))
        {
            transfer.Apply(WindowStatement.Parse(statement));
        }

        var join = graph.Join(block.Address);

        if (state.Allocated || state.PhaseTwo || join is null)
        {
            return false;
        }

        var (some, none) = ((int)block.Exit.Next!.Value, (int)block.Exit.Target!.Value);

        if (block.Exit.Condition == $"{WaveOps.AnyTrue}(active)")
        {
            (some, none) = (none, some);
        }

        if (Returns(graph, some, block.Address, join.Value))
        {
            return false;
        }

        return new SkipRegion(graph, some, join.Value, state, false) { ExchangesRun = true }.Check() is null
            && new SkipRegion(graph, none, join.Value, state, false).Check() is null;
    }

    /// <summary>The blocks with each entered skip a branch again (as the console has it), and the skips' blocks by branch.</summary>
    private static List<CodeBlock> Restored(List<CodeBlock> blocks, IReadOnlyList<Instruction> instructions, IReadOnlySet<long> entered, out Dictionary<long, CodeBlock> skips)
    {
        var restored = new List<CodeBlock>(blocks);
        var starts = blocks.Select(block => block.Address).Order().ToList();
        skips = [];

        foreach (var instruction in instructions.Where(instruction => entered.Contains(instruction.Address) && IsSkip(instruction)))
        {
            var start = starts.LastOrDefault(address => address <= instruction.Address, -1);
            var index = restored.FindIndex(block => block.Address == start);

            if (index < 0 || restored[index].Exit.Kind != BlockExitKind.Jump)
            {
                continue;
            }

            var condition = instruction.Mnemonic == "s_cbranch_execz" ? $"!{WaveOps.AnyTrue}(active)" : $"{WaveOps.AnyTrue}(active)";
            var exit = new BlockExit(BlockExitKind.Conditional, BranchTargets.Target(instruction.Text), instruction.Next, condition);
            restored[index] = restored[index] with { Exit = exit };
            skips[instruction.Address] = restored[index];
        }

        return restored;
    }

    /// <summary>
    /// Whether the path from <paramref name="start"/> comes back to <paramref name="branch"/> before <paramref name="join"/>:
    /// entered, a loop's exit test would never leave the loop.
    /// </summary>
    private static bool Returns(WindowGraph graph, int start, int branch, int join)
    {
        var seen = new HashSet<int>();
        var pending = new Stack<int>([start]);

        while (pending.Count > 0)
        {
            var address = pending.Pop();

            if (address == branch)
            {
                return true;
            }

            if (address == join || !seen.Add(address))
            {
                continue;
            }

            graph.Find(address)?.Successors.ToList().ForEach(pending.Push);
        }

        return false;
    }
}
