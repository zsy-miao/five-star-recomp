// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;
using FiveStar.Shaders.Disassembly;
using FiveStar.Shaders.Translation.Core;

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>
/// The branches on "any lane" of a mask that a two-phase mesh program exchanges through groupshared memory so that it
/// gives console results on narrower hardware waves. A console branch such as <c>s_and_b64 vcc, exec, vcc;
/// s_cbranch_vccnz</c> takes its path when any of the 64 lanes holds the bit, and the path runs with EXEC as it is: a
/// hardware wave holding half the console wave decides on its half, so the two halves can take different paths
/// (MSNC_VS_LinearDepthSkin has seven such branches). When each lane's bit is the console's, every thread deposits its
/// bit, the block yields to the group's barrier step, and every thread of the console wave then takes the path the whole
/// console wave would (ControlFlowTranslator.ExchangeAny). Kept only where every hardware wave of a console wave meets
/// each yield in the same round (<see cref="FirstLaneExchange.Converged"/>) and when the window analysis then passes: it
/// costs a group barrier each time the branch runs.
/// </summary>
internal static partial class AnyLaneExchange
{
    /// <summary>The branch instructions to exchange (address to site) among <paramref name="blocks"/>.</summary>
    public static Dictionary<long, int> Sites(List<CodeBlock> blocks, IReadOnlyList<string> prologue, int threads, IReadOnlyList<Instruction> instructions)
    {
        var sites = new Dictionary<long, int>();
        var entries = new WindowAnalysis(blocks, prologue, threads).EntryFacts();

        if (entries is null)
        {
            return sites;
        }

        foreach (var block in blocks)
        {
            if (entries.TryGetValue(block.Address, out var entry) && Qualifies(block, entry, threads, inexact: true)
                && Branch(blocks, block, instructions) is long branch)
            {
                sites[branch] = sites.Count;
            }
        }

        return sites;
    }

    /// <summary>
    /// The branch on "any lane" of a mask whose lanes hold the console's bits with a path starting at
    /// <paramref name="start"/>; null when there is none. A window with no lane set takes the path its console wave does
    /// not, so an exchange on that path (a yield) is missed by it: exchanged too, the window takes the console's path.
    /// </summary>
    public static long? Enclosing(List<CodeBlock> blocks, IReadOnlyList<string> prologue, int threads, IReadOnlyList<Instruction> instructions, long start)
    {
        var entries = new WindowAnalysis(blocks, prologue, threads).EntryFacts();

        if (entries is null)
        {
            return null;
        }

        var block = blocks.FirstOrDefault(candidate => (candidate.Exit.Target == start || candidate.Exit.Next == start)
            && entries.TryGetValue(candidate.Address, out var entry) && Qualifies(candidate, entry, threads, inexact: false));

        if (block is null)
        {
            return null;
        }

        return Branch(blocks, block, instructions);
    }

    /// <summary>The branch ending the block at <paramref name="address"/> when it is on "any lane" of a mask whose lanes hold the console's bits; else null.</summary>
    public static long? At(List<CodeBlock> blocks, IReadOnlyList<string> prologue, int threads, IReadOnlyList<Instruction> instructions, long address)
    {
        var entries = new WindowAnalysis(blocks, prologue, threads).EntryFacts();
        var block = blocks.FirstOrDefault(candidate => candidate.Address == address);

        if (entries is null || block is null || !entries.TryGetValue(block.Address, out var entry) || !Qualifies(block, entry, threads, inexact: false))
        {
            return null;
        }

        return Branch(blocks, block, instructions);
    }

    /// <summary>The address of the last branch instruction of <paramref name="block"/>.</summary>
    private static long? Branch(List<CodeBlock> blocks, CodeBlock block, IReadOnlyList<Instruction> instructions)
    {
        var end = blocks.Select(other => (long)other.Address).Where(address => address > block.Address).DefaultIfEmpty(long.MaxValue).Min();
        var branch = instructions.LastOrDefault(instruction => instruction.Address >= block.Address && instruction.Address < end
            && BranchTargets.IsBranch(instruction.Mnemonic));

        return branch?.Address;
    }

    /// <summary>
    /// Whether the block ends in a branch on "any lane" of a mask whose lanes hold the console's bits (and, when
    /// <paramref name="inexact"/>, before GS_ALLOC_REQ with the branch itself not the console's).
    /// </summary>
    private static bool Qualifies(CodeBlock block, WindowState entry, int threads, bool inexact)
    {
        var any = AnyPattern().Match(block.Exit.Condition ?? string.Empty);

        if (block.Exit.Kind != BlockExitKind.Conditional || !any.Success)
        {
            return false;
        }

        var state = entry.Clone();
        var transfer = new StatementTransfer(state, threads);

        foreach (var statement in block.Lines.SelectMany(line => line.Split('\n')))
        {
            transfer.Apply(WindowStatement.Parse(statement));
        }

        // After GS_ALLOC_REQ a window may fall a round behind by skipping a region with a yield: FirstLaneExchange.Converged
        // keeps no exchange after one.
        return state.Get(any.Groups["mask"].Value).IsExact && (!inexact || !ValueRules.Condition(block.Exit.Condition!, state).IsExact);
    }

    [GeneratedRegex(@"^!?vw_any\((?<mask>[A-Za-z_]\w*)\)$")]
    private static partial Regex AnyPattern();
}
