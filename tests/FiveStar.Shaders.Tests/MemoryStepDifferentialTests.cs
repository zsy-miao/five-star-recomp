// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Tests.Differential;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Translation;
using Xunit;
using Xunit.Abstractions;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// Wave64 compute programs of the user's dump in their superstep form with memory runs (Waves.SuperstepSplitter.MemoryRuns)
/// against the form with every memory access a step of its own, with the same synthetic inputs: every output word must
/// be equal. The first programs of the sample whose forms differ (FIVESTAR_DIFF_PROGRAMS, default 2) run, or those
/// FIVESTAR_DIFF_NAMES names (as for ExchangeDifferentialTests); FIVESTAR_DIFF_OUT keeps the shaders and gets
/// memory-steps.txt.
/// </summary>
public sealed class MemoryStepDifferentialTests : IClassFixture<WarpFixture>
{
    private const int DefaultPrograms = 2;

    // Programs looked at per one wanted: few compute programs are wave64 with memory accesses that follow each other.
    private const int Candidates = 40;

    private readonly WarpFixture _fixture;
    private readonly ITestOutputHelper _output;

    public MemoryStepDifferentialTests(WarpFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [RealProgramTheory]
    [InlineData("cs")]
    public void The_superstep_form_gives_the_same_outputs_with_and_without_memory_runs(string stage)
    {
        var count = ExchangeDifferentialTests.Number(ControlFlowDifferentialTests.ProgramsVariable, DefaultPrograms);
        var output = Environment.GetEnvironmentVariable(ControlFlowDifferentialTests.OutputVariable);
        var folder = Path.Combine(_fixture.Folder, "memory-steps");

        if (!string.IsNullOrWhiteSpace(output))
        {
            folder = Path.Combine(output, "memory-steps");
        }

        Directory.CreateDirectory(folder);
        var runner = new DifferentialRunner(_fixture, folder, backend: false);
        var outcomes = new List<DifferentialOutcome>();
        var named = ExchangeDifferentialTests.Named();
        var paths = named ?? ProgramSample.Of(RealProgramTheoryAttribute.Folder!, ShaderStages.FromProfileName(stage)!.Value, count * Candidates);

        foreach (var path in paths)
        {
            var outcome = runner.RunMemorySteps(path, anySize: named is not null);

            if (named is null && outcome.Verdict is DifferentialVerdict.Skipped or DifferentialVerdict.SameText)
            {
                continue;
            }

            outcomes.Add(outcome);
            _output.WriteLine($"{outcome.Name}: {outcome.Verdict} {outcome.Detail}");

            if (!string.IsNullOrWhiteSpace(output))
            {
                File.AppendAllLines(Path.Combine(folder, "memory-steps.txt"), [$"{outcome.Name}\t{outcome.Verdict}\t{outcome.Detail}"]);
            }

            if (named is null && outcomes.Count == count)
            {
                break;
            }
        }

        var wrong = outcomes.Where(outcome => outcome.Verdict == DifferentialVerdict.Mismatch).ToList();

        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Select(outcome => $"{outcome.Name}: {outcome.Detail}")));
    }
}
