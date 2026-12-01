// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Tests.Cases;
using FiveStar.Shaders.Tests.Toolchain;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// Handwritten compute programs (thread / group ids, user SGPRs, LDS, wave operations as wave32 and wave64, buffer and
/// global memory, atomics) translated, run on WARP and compared with the ISA reference model per thread.
/// </summary>
public sealed class ComputeShaderTests : IClassFixture<WarpFixture>
{
    private const int HalfWave = 32;

    /// <summary>A superstep stop at a wave operation or a memory step.</summary>
    private const string Stop = "pc = PC_WAVE;";

    private const string FullWaveReason = "needs a PC wave as wide as the AMD wave (32 or 64 lanes); WARP runs 4-lane waves";

    private readonly WarpFixture _fixture;

    public ComputeShaderTests(WarpFixture fixture)
    {
        _fixture = fixture;
    }

    public static TheoryData<string> Cases => [.. ComputeCases.All().Select(testCase => testCase.Name)];

    public static TheoryData<string> BackendCases => [.. ComputeCases.All().Where(testCase => !testCase.DxcOnly).Select(testCase => testCase.Name)];

    public static TheoryData<string> FullWaveCases => [.. ComputeCases.FullWave().Select(testCase => testCase.Name)];

    public static TheoryData<string> Wave64Cases =>
        [.. ComputeWaveCases.All().Concat(ComputeWaveCases.FullWave()).Where(testCase => testCase.Wave == 64).Select(testCase => testCase.Name)];

    [WarpTheory]
    [MemberData(nameof(Wave64Cases))]
    public void A_wave64_program_runs_as_its_thread_group_on_narrower_waves(string name)
    {
        var mismatches = new ComputeCaseRunner(_fixture).RunGroupWave(ComputeCases.Find(name));

        Assert.True(mismatches.Count == 0, $"{mismatches.Count} mismatches:\n{string.Join("\n", mismatches.Take(16))}");
    }

    /// <summary>
    /// A wave64 program whose lane reads stay inside 32-lane halves runs pinned to 32 lanes with its threads numbered from
    /// the hardware waves (Waves.HalfLanes) and gives every thread the console's result; the others are not in halves. On
    /// a device with 32-lane waves only (FIVESTAR_TEST_ADAPTER=hardware).
    /// </summary>
    [WarpTheory]
    [MemberData(nameof(Wave64Cases))]
    public void A_wave64_program_whose_lane_reads_stay_in_halves_runs_in_32_lane_waves(string name)
    {
        // The form is pinned to 32 lanes, which WARP (4-lane waves) refuses: it runs with FIVESTAR_TEST_ADAPTER=hardware.
        if (_fixture.ComputeWaveSize < HalfWave)
        {
            return;
        }

        var mismatches = new ComputeCaseRunner(_fixture).RunHalfLanes(ComputeCases.Find(name));

        Assert.True(mismatches is null || mismatches.Count == 0, $"{mismatches?.Count} mismatches:\n{string.Join("\n", (mismatches ?? []).Take(16))}");
    }

    /// <summary>Swizzles stay in halves; a readlane of lane 32 and above reads the other half.</summary>
    [WarpFact]
    public void Swizzles_run_in_halves_and_a_readlane_does_not()
    {
        var runner = new ComputeCaseRunner(_fixture);
        var wave64 = ComputeWaveCases.All().Where(testCase => testCase.Wave == 64).ToList();
        var swizzle = runner.HalfLanesForm(wave64.First(testCase => testCase.Name.StartsWith("cs_ds_swizzle", StringComparison.Ordinal)));

        Assert.NotNull(swizzle);
        Assert.Contains("[WaveSize(32)]\n[numthreads(", swizzle, StringComparison.Ordinal);
        Assert.Contains("in_gi = vw_half_thread(in_gi);", swizzle, StringComparison.Ordinal);
        Assert.Null(runner.HalfLanesForm(wave64.First(testCase => testCase.Name.StartsWith("cs_readlane", StringComparison.Ordinal))));
    }

    // Raw programs number their threads for 64-thread groups; ds_permute's loop over lanes has no superstep form.
    // Each with and without the liveness carry.
    public static TheoryData<string, bool> SuperstepCases
    {
        get
        {
            var data = new TheoryData<string, bool>();
            var cases = ComputeWaveCases.All().Concat(ComputeWaveCases.FullWave())
                .Where(testCase => testCase.Wave == 64 && !testCase.Raw && !testCase.Name.StartsWith("cs_ds_permute", StringComparison.Ordinal));

            foreach (var testCase in cases)
            {
                data.Add(testCase.Name, false);
                data.Add(testCase.Name, true);
            }

            return data;
        }
    }

    [WarpTheory]
    [MemberData(nameof(SuperstepCases))]
    public void A_wave64_program_runs_in_supersteps_with_several_waves_per_group(string name, bool carry)
    {
        var mismatches = new ComputeCaseRunner(_fixture).RunSupersteps(ComputeCases.Find(name), carry);

        Assert.True(mismatches.Count == 0, $"{mismatches.Count} mismatches:\n{string.Join("\n", mismatches.Take(16))}");
    }

    [WarpFact]
    public void A_readfirstlane_of_a_value_every_lane_holds_takes_no_superstep_stop()
    {
        var hlsl = new ComputeCaseRunner(_fixture).TranslateSupersteps(ComputeCases.Find(ComputeWaveCases.UniformFirstLane));

        Assert.Contains("s23 = v12;", hlsl, StringComparison.Ordinal);
        Assert.DoesNotContain("s24 = v13;", hlsl, StringComparison.Ordinal);
    }

    [WarpFact]
    public void Lds_stores_and_reads_in_a_row_take_one_superstep_stop_each_run()
    {
        var runner = new ComputeCaseRunner(_fixture);
        var testCase = ComputeCases.Find(ComputeWaveCases.LdsClearRun);
        var runs = runner.TranslateSupersteps(testCase).Split(Stop);
        string[] plain;
        FiveStar.Shaders.Translation.Waves.SuperstepSplitter.PlainMemorySteps = true;

        try
        {
            plain = runner.TranslateSupersteps(testCase).Split(Stop);
        }
        finally
        {
            FiveStar.Shaders.Translation.Waves.SuperstepSplitter.PlainMemorySteps = false;
        }

        // The four LDS stores between two stops, the three LDS reads between two; each a step of its own without runs.
        Assert.Contains(runs, step => Count(step, "] = v") == 4);
        Assert.Contains(runs, step => Count(step, " = g_lds[") == 3);
        Assert.All(plain, step => Assert.True(Count(step, "g_lds[") <= 1));
        Assert.True(runs.Length < plain.Length);

        static int Count(string text, string part)
        {
            return text.Split(part).Length - 1;
        }
    }

    [WarpFact]
    public void A_compute_program_with_packed_f16_arithmetic_converts_by_f32_arithmetic()
    {
        var runner = new ComputeCaseRunner(_fixture);
        var packed = runner.Translate(ComputeCases.Find(ComputeWaveCases.PackedHalfMath));
        var other = runner.Translate(ComputeCases.Find(ComputeWaveCases.UniformFirstLane));

        Assert.Contains("uint f32tof16_even(float f)", packed, StringComparison.Ordinal);
        Assert.Contains("f32tof16_even(f16tof32(", packed, StringComparison.Ordinal);
        Assert.DoesNotContain("f32tof16_rne(", packed, StringComparison.Ordinal);
        Assert.DoesNotContain("f32tof16_even", other, StringComparison.Ordinal);
    }

    [WarpFact]
    public void A_branch_over_a_loop_is_not_entered_always_in_the_superstep_form()
    {
        var hlsl = new ComputeCaseRunner(_fixture).TranslateSupersteps(ComputeWaveCases.LoopInSkippedPathCase());

        Assert.DoesNotContain("pc = (false) ?", hlsl, StringComparison.Ordinal);
        Assert.DoesNotContain("pc = (true) ?", hlsl, StringComparison.Ordinal);
    }

    [WarpTheory]
    [MemberData(nameof(BackendCases))]
    public void The_dxil_backend_computes_what_the_isa_defines(string name)
    {
        var mismatches = new ComputeCaseRunner(_fixture).RunDirect(ComputeCases.Find(name));

        Assert.True(mismatches.Count == 0, $"{mismatches.Count} mismatches:\n{string.Join("\n", mismatches.Take(16))}");
    }

    [WarpTheory]
    [MemberData(nameof(Cases))]
    [MemberData(nameof(FullWaveCases), Skip = FullWaveReason)]
    public void A_compute_program_computes_what_the_isa_defines(string name)
    {
        var mismatches = new ComputeCaseRunner(_fixture).Run(ComputeCases.Find(name));

        Assert.True(mismatches.Count == 0, $"{mismatches.Count} mismatches:\n{string.Join("\n", mismatches.Take(16))}");
    }
}
