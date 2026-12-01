// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Translation.Core;
using FiveStar.Shaders.Translation.Waves;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// One group round serves every ballot, any and count of the mask the last round took, until something that mask
/// reads is written: a ballot's .y after its .x was a round of its own. The WARP cases of the superstep form (compute,
/// mesh, probe) check that the programs still compute what the ISA model says.
/// </summary>
public sealed class SuperstepSplitterTests
{
    private static readonly int[] OneStoreEach = [1, 1, 1, 1];
    private static readonly string[] AfterTheSteps = ["  s1 = 0x1u;"];

    [Fact]
    public void A_ballot_reuses_the_last_round_of_its_mask_until_the_mask_is_written()
    {
        List<string> lines =
        [
            "  uint _t1 = vw_ballot(m_s4).x;",
            "  s4 = _t1;",
            "  uint _t2 = vw_ballot(m_s4).y;",
            "  s5 = _t2;",
            "  scc = vw_any((m_s4));",
            "  m_s4 = active && lane_bit(s4, s5);",
            "  uint _t3 = vw_ballot(m_s4).x;",
            "  s6 = _t3;",
            "  pc = PC_END;",
        ];
        var blocks = new List<CodeBlock> { new(0, lines, new BlockExit(BlockExitKind.End, null, null, null)) };

        var split = new SuperstepSplitter().Split(blocks);

        // One round for m_s4's .x, .y and any; a second after m_s4 is written.
        Assert.Equal(3, split.Count);
        Assert.Equal(2, split.SelectMany(block => block.Lines).Count(line => line.Contains("vw_ss_put", StringComparison.Ordinal)));
    }

    [Fact]
    public void Lds_stores_to_literal_addresses_in_a_row_are_one_step()
    {
        List<string> lines =
        [
            "  v4 = select(active, (uint)(0xc00u), v4);",
            "  v5 = select(active, (uint)(0x0u), v5);",
            "  uint _t1 = v4;",
            "  if (active) g_lds[((_t1 + 112u) >> 2) + 0] = v5;",
            "  if (active) g_lds[((_t1 + 116u) >> 2) + 0] = v5;",
            "  uint _t2 = v4;",
            "  if (active) g_lds[(_t2 >> 2) + 0] = v5;",
            "  uint _t3 = (v4 + 8u);",
            "  if (active) g_lds[(_t3 >> 2) + 0] = v5;",
            "  s1 = 0x1u;",
        ];

        var split = Split(lines, runs: true);

        // A stop before the run and one after it; the four stores and the copies between them are one part.
        Assert.Equal(3, split.Count);
        Assert.Equal(4, split[1].Lines.Count(line => line.Contains("g_lds[", StringComparison.Ordinal)));
        Assert.Contains("  s1 = 0x1u;", split[1].Lines);
        Assert.Equal(9, Split(lines, runs: false).Count);
    }

    [Fact]
    public void A_store_whose_address_is_no_literal_or_follows_a_write_to_exec_is_a_step_of_its_own()
    {
        List<string> lines =
        [
            "  v4 = select(active, (uint)(0xc00u), v4);",
            "  uint _t1 = v4;",
            "  if (active) g_lds[((_t1 + 0u) >> 2) + 0] = v5;",
            "  uint _t2 = v9;",
            "  if (active) g_lds[((_t2 + 4u) >> 2) + 0] = v5;",
            "  active = active && (s9 > v2);",
            "  uint _t3 = v4;",
            "  if (active) g_lds[((_t3 + 8u) >> 2) + 0] = v5;",
            "  v4 = select(active, (uint)(0x10u), v4);",
            "  v4 = v4 + v1;",
            "  uint _t4 = v4;",
            "  if (active) g_lds[((_t4 + 8u) >> 2) + 0] = v5;",
        ];

        var split = Split(lines, runs: true);
        var stores = split.Select(block => block.Lines.Count(line => line.Contains("g_lds[", StringComparison.Ordinal))).Where(count => count > 0).ToList();

        // v9 is no literal, EXEC is written before the third store, and v4 is computed before the fourth.
        Assert.Equal(OneStoreEach, stores);
    }

    [Fact]
    public void Lds_reads_in_a_row_are_one_step_and_a_store_after_them_another()
    {
        List<string> lines =
        [
            "  uint _t1 = v2;",
            "  if (active) v0 = g_lds[((_t1 + 0u) >> 2) + 0];",
            "  if (active) v1 = g_lds[((_t1 + 4u) >> 2) + 0];",
            "  v3 = select(active, (uint)(v0 + v1), v3);",
            "  uint _t2 = v2;",
            "  if (active) v6 = g_lds[(_t2 >> 2) + 0];",
            "  if (active) g_lds[(_t2 >> 2) + 0] = v3;",
            "  uint _la1 = 0; if (active) InterlockedOr(g_lds[_t2 >> 2], v0, _la1);",
            "  s1 = 0x1u;",
        ];

        var split = Split(lines, runs: true);

        // Before the reads, between reads and store, between store and atomic, after the atomic: four stops.
        Assert.Equal(5, split.Count);
        Assert.Equal(3, split[1].Lines.Count(line => line.Contains("= g_lds[", StringComparison.Ordinal)));
        Assert.Contains(split[2].Lines, line => line.Contains("] = v3;", StringComparison.Ordinal));
        Assert.Contains(split[3].Lines, line => line.Contains("InterlockedOr", StringComparison.Ordinal));
        Assert.Equal(AfterTheSteps, split[4].Lines);
        Assert.Equal(11, Split(lines, runs: false).Count);
    }

    [Fact]
    public void A_memory_run_ends_before_the_block_moves_the_program_counter_on()
    {
        List<string> lines =
        [
            "  v4 = select(active, (uint)(0x40u), v4);",
            "  uint _t1 = v4;",
            "  if (active) g_lds[(_t1 >> 2) + 0] = v5;",
            "  if (active) g_lds[((_t1 + 4u) >> 2) + 0] = v5;",
            "  pc = 0x5c;",
        ];

        var split = Split(lines, runs: true);

        // The stores' step ends with its stop; the jump is the first line after it, as with a step for each store.
        Assert.Equal(3, split.Count);
        Assert.Equal(2, split[1].Lines.Count(line => line.Contains("g_lds[", StringComparison.Ordinal)));
        Assert.EndsWith("pc = PC_WAVE;", split[1].Lines[^1], StringComparison.Ordinal);
        Assert.Equal("  pc = 0x5c;", split[2].Lines.Single());
    }

    [Fact]
    public void A_wave_operation_or_a_barrier_ends_a_memory_step()
    {
        List<string> lines =
        [
            "  if (active) v0 = g_lds[(_t1 >> 2) + 0];",
            "  scc = vw_any(m_s4);",
            "  if (active) v1 = g_lds[(_t1 >> 2) + 0];",
            "  GroupMemoryBarrierWithGroupSync();",
            "  if (active) v2 = g_lds[(_t1 >> 2) + 0];",
        ];

        var split = Split(lines, runs: true);

        Assert.Equal(3, split.Count(block => block.Lines.Any(line => line.Contains("= g_lds[", StringComparison.Ordinal))));
        Assert.All(split, block => Assert.True(block.Lines.Count(line => line.Contains("= g_lds[", StringComparison.Ordinal)) <= 1));
    }

    private static List<CodeBlock> Split(List<string> lines, bool runs)
    {
        var blocks = new List<CodeBlock> { new(0, [.. lines], new BlockExit(BlockExitKind.End, null, null, null)) };

        return new SuperstepSplitter { MemoryRuns = runs }.Split(blocks);
    }
}
