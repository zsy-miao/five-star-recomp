// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Tests.Differential;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Translation;
using Xunit;
using Xunit.Abstractions;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// Wave64 compute programs of the user's dump that run in 32-lane halves (Waves.HalfLanes) against the form they ran in
/// before on 32-lane hardware (group-wave or superstep), with the same synthetic inputs: every output word must be equal.
/// The first programs of the sample that run in halves (FIVESTAR_DIFF_PROGRAMS, default 2) run, or those
/// FIVESTAR_DIFF_NAMES names (as for ExchangeDifferentialTests); FIVESTAR_DIFF_OUT keeps the shaders and gets halves.txt.
/// </summary>
public sealed class HalfLanesDifferentialTests : IClassFixture<WarpFixture>
{
    private const int DefaultPrograms = 2;

    // Programs looked at per one wanted: about one wave64 compute program in twenty runs in halves.
    private const int Candidates = 40;

    private readonly WarpFixture _fixture;
    private readonly ITestOutputHelper _output;

    public HalfLanesDifferentialTests(WarpFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [RealProgramTheory]
    [InlineData("cs")]
    public void Programs_in_halves_write_what_their_earlier_form_writes(string stage)
    {
        var count = ExchangeDifferentialTests.Number(ControlFlowDifferentialTests.ProgramsVariable, DefaultPrograms);
        var output = Environment.GetEnvironmentVariable(ControlFlowDifferentialTests.OutputVariable);
        var folder = Path.Combine(_fixture.Folder, "halves");

        if (!string.IsNullOrWhiteSpace(output))
        {
            folder = Path.Combine(output, "halves");
        }

        Directory.CreateDirectory(folder);
        var runner = new DifferentialRunner(_fixture, folder, backend: false);
        var outcomes = new List<DifferentialOutcome>();
        var named = ExchangeDifferentialTests.Named();
        var paths = named ?? ProgramSample.Of(RealProgramTheoryAttribute.Folder!, ShaderStages.FromProfileName(stage)!.Value, count * Candidates);

        foreach (var path in paths)
        {
            var outcome = runner.RunHalfLanes(path);

            if (named is null && outcome.Verdict == DifferentialVerdict.Skipped)
            {
                continue;
            }

            outcomes.Add(outcome);
            _output.WriteLine($"{outcome.Name}: {outcome.Verdict} {outcome.Detail}");

            if (!string.IsNullOrWhiteSpace(output))
            {
                File.AppendAllLines(Path.Combine(folder, "halves.txt"), [$"{outcome.Name}\t{outcome.Verdict}\t{outcome.Detail}"]);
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
