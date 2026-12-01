// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Tests.Cases;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Translation;
using FiveStar.Shaders.Translation.Core;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// The loop cap only keeps the device alive; reaching it is a bug to fix (a wrong input or translation). A program
/// whose loops spend the cap, or whose dispatch form runs out of blocks, counts it in its slot of the cap table (dword
/// 3, once per wave), which the loader reports by name; one that stays under the cap counts nothing. Two programs whose
/// ids share the low bits count in slots of their own.
/// </summary>
public sealed class LoopCapCountTests : IClassFixture<WarpFixture>
{
    private const uint Id = 0x2A7;
    private const int LoopDword = 3;

    private readonly WarpFixture _fixture;

    public LoopCapCountTests(WarpFixture fixture)
    {
        _fixture = fixture;
    }

    [WarpFact]
    public void A_program_that_reaches_the_loop_cap_is_counted_and_one_under_it_is_not()
    {
        var runner = new ComputeCaseRunner(_fixture);
        var nested = ComputeCases.All().Single(testCase => testCase.Name == "cs_loop_cap");

        // Two nested loops of 1,000 iterations: past the compute cap of 65,536 in every lane.
        var (mismatches, slot) = runner.RunCapCounted(nested, Id);
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.Take(8)));
        Assert.Equal(Id, slot[0]);
        Assert.True(slot[LoopDword] > 0, $"no wave counted past the loop cap: {string.Join(", ", slot)}");
        Assert.Equal(0u, slot[1]);
        Assert.Equal(0u, slot[2]);

        // Bounds of 10: 100 iterations, nothing counted.
        var (few, quiet) = runner.RunCapCounted(nested with { User = [10], Expect = _ => [10 * 10] }, Id);
        Assert.True(few.Count == 0, string.Join("\n", few.Take(8)));
        Assert.Equal([0u, 0u, 0u, 0u], quiet);
    }

    [WarpFact]
    public void The_dispatch_form_counts_a_wave_that_runs_out_of_blocks()
    {
        var runner = new ComputeCaseRunner(_fixture);
        var twenty = ComputeCases.All().Single(testCase => testCase.Name == "cs_loop_cap") with { User = [20], Expect = _ => [20 * 20] };

        // 400 iterations of the inner loop, about 440 blocks: past 256 (one allowed iteration), under 16,384 (64).
        var (_, capped) = runner.RunCapTable(twenty, Id, EmptyTable(), program => Dispatch(program, 1));
        var slot = Slot(capped, Id);
        Assert.Equal(Id, slot[0]);
        Assert.True(slot[LoopDword] > 0, $"no wave counted past the block cap: {string.Join(", ", slot)}");
        Assert.Equal(0u, slot[1]);
        Assert.Equal(0u, slot[2]);

        var (few, quiet) = runner.RunCapTable(twenty, Id, EmptyTable(), program => Dispatch(program, 64));
        Assert.True(few.Count == 0, string.Join("\n", few.Take(8)));
        Assert.Equal([0u, 0u, 0u, 0u], Slot(quiet, Id));
    }

    [WarpFact]
    public void Programs_whose_ids_share_a_slot_count_under_their_own_ids()
    {
        var runner = new ComputeCaseRunner(_fixture);
        var nested = ComputeCases.All().Single(testCase => testCase.Name == "cs_loop_cap");

        // Another program with the same low ten bits already counted in this program's first slot.
        const uint Other = Id + ComputeCaseRunner.CapSlots;
        var table = EmptyTable();
        table[Start(Id)] = Other;
        table[Start(Id) + LoopDword] = 7;

        var (mismatches, after) = runner.RunCapTable(nested, Id, table, ShaderWorkbench.Translate);
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.Take(8)));
        Assert.Equal([Other, 0u, 0u, 7u], Slot(after, Id));
        var next = after[(Start(Id) + ComputeCaseRunner.CapSlotDwords)..(Start(Id) + (2 * ComputeCaseRunner.CapSlotDwords))];
        Assert.Equal(Id, next[0]);
        Assert.True(next[LoopDword] > 0, $"no wave counted past the loop cap: {string.Join(", ", next)}");

        // The next run finds its slot again.
        var (_, again) = runner.RunCapTable(nested, Id, after, ShaderWorkbench.Translate);
        Assert.Equal([Other, 0u, 0u, 7u], Slot(again, Id));
        Assert.True(again[Start(Id) + ComputeCaseRunner.CapSlotDwords + LoopDword] > next[LoopDword]);
        Assert.Equal(2, Enumerable.Range(0, ComputeCaseRunner.CapSlots).Count(index => again[index * ComputeCaseRunner.CapSlotDwords] != 0));
    }

    /// <summary>The dispatch form (no structured loops) with <paramref name="iterations"/> allowed iterations, 256 blocks each.</summary>
    private static string Dispatch(ShaderProgram program, long iterations)
    {
        var options = new TranslationOptions(StructuredControlFlow: false, PinWaveSize: false, EmulateWaveSize: true) { Loops = new LoopCaps(iterations, iterations, iterations, 256) };

        return HlslTranslator.Translate(program, options).Hlsl;
    }

    private static uint[] EmptyTable()
    {
        return new uint[ComputeCaseRunner.CapSlots * ComputeCaseRunner.CapSlotDwords];
    }

    private static int Start(uint id)
    {
        return (int)(id & (ComputeCaseRunner.CapSlots - 1)) * ComputeCaseRunner.CapSlotDwords;
    }

    private static uint[] Slot(uint[] table, uint id)
    {
        return table[Start(id)..(Start(id) + ComputeCaseRunner.CapSlotDwords)];
    }
}
