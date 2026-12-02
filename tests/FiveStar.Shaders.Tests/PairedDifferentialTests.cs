// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Tests.Differential;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Translation;
using Xunit;
using Xunit.Abstractions;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// The paired form (Waves.PairedLanes) on real mesh programs of the user's dump: each program held back on 32-lane waves
/// runs in its paired form and in its superstep form with the same synthetic inputs, and every output word must be
/// equal. The programs of FIVESTAR_DIFF_NAMES_FILE or FIVESTAR_DIFF_NAMES, else the first FIVESTAR_DIFF_PROGRAMS
/// (default 2) of the sample that have a paired form; FIVESTAR_DIFF_SEEDS input sets each (default 3). The paired form
/// needs 32-lane hardware waves: run with FIVESTAR_TEST_ADAPTER=hardware on such a GPU. FIVESTAR_DIFF_OUT gets paired.txt.
/// </summary>
public sealed class PairedDifferentialTests : IClassFixture<WarpFixture>
{
    private const int DefaultPrograms = 2;
    private const int DefaultSeeds = 3;
    private const int Candidates = 30;
    private const int LoopSteps = 1 << 16;

    private readonly WarpFixture _fixture;
    private readonly ITestOutputHelper _output;

    public PairedDifferentialTests(WarpFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [RealProgramTheory]
    [InlineData("ms")]
    public void Paired_programs_write_what_their_superstep_form_writes(string stage)
    {
        var count = Number(ControlFlowDifferentialTests.ProgramsVariable, DefaultPrograms);
        var output = Environment.GetEnvironmentVariable(ControlFlowDifferentialTests.OutputVariable);
        var root = string.IsNullOrWhiteSpace(output) ? _fixture.Folder : output;
        var folder = Path.Combine(root, "paired");

        Directory.CreateDirectory(folder);
        var runner = new DifferentialRunner(_fixture, folder, backend: false) { InputSets = Number(ExchangeDifferentialTests.SeedsVariable, DefaultSeeds), LoopSteps = LoopSteps };
        var named = ExchangeDifferentialTests.Named();
        var paths = named ?? ProgramSample.Of(RealProgramTheoryAttribute.Folder!, ShaderStages.FromProfileName(stage)!.Value, count * Candidates);
        var outcomes = new List<DifferentialOutcome>();

        foreach (var path in paths)
        {
            var outcome = runner.RunPaired(path, int.MaxValue);

            if (named is null && outcome.Verdict == DifferentialVerdict.Skipped)
            {
                continue;
            }

            outcomes.Add(outcome);
            _output.WriteLine($"{outcome.Name}: {outcome.Verdict} {outcome.Detail}");

            if (!string.IsNullOrWhiteSpace(output))
            {
                File.AppendAllLines(Path.Combine(folder, "paired.txt"), [$"{outcome.Name}\t{outcome.Verdict}\t{outcome.Detail}"]);
            }

            if (named is null && outcomes.Count == count)
            {
                break;
            }
        }

        var wrong = outcomes.Where(outcome => outcome.Verdict == DifferentialVerdict.Mismatch).ToList();

        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Select(outcome => $"{outcome.Name}: {outcome.Detail}")));
    }

    private static int Number(string variable, int fallback)
    {
        var text = Environment.GetEnvironmentVariable(variable);

        if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return fallback;
    }
}
