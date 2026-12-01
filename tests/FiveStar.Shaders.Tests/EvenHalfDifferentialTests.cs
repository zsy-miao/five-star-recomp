// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Tests.Differential;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Translation;
using Xunit;
using Xunit.Abstractions;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// Compute programs of the user's dump with packed f16 arithmetic, with the arithmetic f32-to-f16 conversion
/// (Core.EvenHalf) against the runtime's integer one, with the same synthetic inputs: every output word must be equal.
/// The first programs of the sample whose texts differ (FIVESTAR_DIFF_PROGRAMS, default 2) run, or those
/// FIVESTAR_DIFF_NAMES names (as for ExchangeDifferentialTests); FIVESTAR_DIFF_OUT keeps the shaders and gets
/// even-halves.txt.
/// </summary>
public sealed class EvenHalfDifferentialTests : IClassFixture<WarpFixture>
{
    private const int DefaultPrograms = 2;

    // Programs looked at per one wanted: about one compute program in thirty has packed f16 arithmetic.
    private const int Candidates = 40;

    private readonly WarpFixture _fixture;
    private readonly ITestOutputHelper _output;

    public EvenHalfDifferentialTests(WarpFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [RealProgramTheory]
    [InlineData("cs")]
    public void Programs_with_packed_f16_arithmetic_write_the_same_with_either_conversion(string stage)
    {
        var count = ExchangeDifferentialTests.Number(ControlFlowDifferentialTests.ProgramsVariable, DefaultPrograms);
        var output = Environment.GetEnvironmentVariable(ControlFlowDifferentialTests.OutputVariable);
        var folder = Path.Combine(_fixture.Folder, "even-halves");

        if (!string.IsNullOrWhiteSpace(output))
        {
            folder = Path.Combine(output, "even-halves");
        }

        Directory.CreateDirectory(folder);
        var runner = new DifferentialRunner(_fixture, folder, backend: false);
        var outcomes = new List<DifferentialOutcome>();
        var named = ExchangeDifferentialTests.Named();
        var paths = named ?? ProgramSample.Of(RealProgramTheoryAttribute.Folder!, ShaderStages.FromProfileName(stage)!.Value, count * Candidates);

        foreach (var path in paths)
        {
            var outcome = runner.RunEvenHalves(path);

            if (named is null && outcome.Verdict is DifferentialVerdict.Skipped or DifferentialVerdict.SameText)
            {
                continue;
            }

            outcomes.Add(outcome);
            _output.WriteLine($"{outcome.Name}: {outcome.Verdict} {outcome.Detail}");

            if (!string.IsNullOrWhiteSpace(output))
            {
                File.AppendAllLines(Path.Combine(folder, "even-halves.txt"), [$"{outcome.Name}\t{outcome.Verdict}\t{outcome.Detail}"]);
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
