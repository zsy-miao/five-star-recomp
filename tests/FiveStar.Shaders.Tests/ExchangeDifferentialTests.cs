// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Shaders.Tests.Differential;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Translation;
using Xunit;
using Xunit.Abstractions;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// Wave exchanges (Waves.AnyLaneExchange, Waves.EnteredSkips) on real mesh programs of the user's dump: the first
/// programs of the sample (FIVESTAR_DIFF_PROGRAMS, default 2) whose native form exchanges run in that form and in their
/// superstep form with the same synthetic inputs, and every output word must be equal. FIVESTAR_DIFF_NAMES (name parts,
/// comma separated) runs those programs instead, FIVESTAR_DIFF_SEEDS sets the input sets per program (default 3) and
/// FIVESTAR_DIFF_MAX_SOURCE the largest form compared (characters, default 400,000). FIVESTAR_DIFF_OUT keeps the shaders
/// and gets exchanges.txt.
/// </summary>
public sealed class ExchangeDifferentialTests : IClassFixture<WarpFixture>
{
    public const string NamesVariable = "FIVESTAR_DIFF_NAMES";
    public const string SeedsVariable = "FIVESTAR_DIFF_SEEDS";
    public const string MaxSourceVariable = "FIVESTAR_DIFF_MAX_SOURCE";
    public const string NamesFileVariable = "FIVESTAR_DIFF_NAMES_FILE";

    private const int DefaultPrograms = 2;
    private const int DefaultSeeds = 3;
    private const int DefaultMaxSource = 400_000;

    // Programs looked at per one wanted: about one mesh program in thirty exchanges.
    private const int Candidates = 60;

    // A superstep round is an iteration of the phase loop, and so is a step to a shared case.
    private const int LoopSteps = 1 << 16;

    private readonly WarpFixture _fixture;
    private readonly ITestOutputHelper _output;

    public ExchangeDifferentialTests(WarpFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [RealProgramTheory]
    [InlineData("ms")]
    public void Programs_with_wave_exchanges_write_what_their_superstep_form_writes(string stage)
    {
        var count = Number(ControlFlowDifferentialTests.ProgramsVariable, DefaultPrograms);
        var maxSource = Number(MaxSourceVariable, DefaultMaxSource);
        var output = Environment.GetEnvironmentVariable(ControlFlowDifferentialTests.OutputVariable);
        var folder = Path.Combine(_fixture.Folder, "exchanges");

        if (!string.IsNullOrWhiteSpace(output))
        {
            folder = Path.Combine(output, "exchanges");
        }

        Directory.CreateDirectory(folder);
        var runner = new DifferentialRunner(_fixture, folder, backend: false) { InputSets = Number(SeedsVariable, DefaultSeeds), LoopSteps = LoopSteps };
        var outcomes = new List<DifferentialOutcome>();
        var named = Named();
        var paths = named ?? ProgramSample.Of(RealProgramTheoryAttribute.Folder!, ShaderStages.FromProfileName(stage)!.Value, count * Candidates);

        foreach (var path in paths)
        {
            var outcome = runner.RunExchanges(path, maxSource);

            if (named is null && outcome.Verdict == DifferentialVerdict.Skipped && !outcome.Detail.StartsWith("build:", StringComparison.Ordinal))
            {
                continue;
            }

            outcomes.Add(outcome);
            _output.WriteLine($"{outcome.Name}: {outcome.Verdict} {outcome.Detail}");

            if (!string.IsNullOrWhiteSpace(output))
            {
                File.AppendAllLines(Path.Combine(folder, "exchanges.txt"), [$"{outcome.Name}\t{outcome.Verdict}\t{outcome.Detail}"]);
            }

            if (named is null && outcomes.Count == count)
            {
                break;
            }
        }

        var wrong = outcomes.Where(outcome => outcome.Verdict == DifferentialVerdict.Mismatch).ToList();

        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Select(outcome => $"{outcome.Name}: {outcome.Detail}")));
    }

    /// <summary>
    /// Mesh programs in the form the window analysis gives them now against the form it gave them before the active-lane
    /// facts (Waves.ActiveLaneFacts): every one whose form changed (native or superstep) must write the same words.
    /// The programs of FIVESTAR_DIFF_NAMES_FILE (a scene's, one name a line) or FIVESTAR_DIFF_NAMES; skipped without.
    /// </summary>
    [RealProgramTheory]
    [InlineData("ms")]
    public void Native_mesh_programs_write_what_their_earlier_form_writes(string stage)
    {
        var named = Named();

        if (named is null || stage != "ms")
        {
            return;
        }

        var output = Environment.GetEnvironmentVariable(ControlFlowDifferentialTests.OutputVariable);
        var folder = Path.Combine(_fixture.Folder, "earlier");

        if (!string.IsNullOrWhiteSpace(output))
        {
            folder = Path.Combine(output, "earlier");
        }

        Directory.CreateDirectory(folder);
        var runner = new DifferentialRunner(_fixture, folder, backend: false) { InputSets = Number(SeedsVariable, DefaultSeeds), LoopSteps = LoopSteps };
        var outcomes = named.Select(path => runner.RunAgainstEarlierAnalysis(path, Number(MaxSourceVariable, int.MaxValue))).ToList();

        foreach (var outcome in outcomes)
        {
            _output.WriteLine($"{outcome.Name}: {outcome.Verdict} {outcome.Detail}");
        }

        var wrong = outcomes.Where(outcome => outcome.Verdict == DifferentialVerdict.Mismatch).ToList();

        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Select(outcome => $"{outcome.Name}: {outcome.Detail}")));
    }

    /// <summary>The programs FIVESTAR_DIFF_NAMES names, or null.</summary>
    internal static List<string>? Named()
    {
        var names = Environment.GetEnvironmentVariable(NamesVariable);
        var file = Environment.GetEnvironmentVariable(NamesFileVariable);

        // A file of program names, one a line: more than an environment variable holds (a scene's mesh programs).
        if (!string.IsNullOrWhiteSpace(file))
        {
            var listed = File.ReadAllLines(file).Select(line => line.Trim()).Where(line => line.Length > 0).ToHashSet(StringComparer.Ordinal);

            return [.. Directory.GetFiles(RealProgramTheoryAttribute.Folder!, "*.fssm").Where(path => listed.Contains(Path.GetFileNameWithoutExtension(path))).Order(StringComparer.Ordinal)];
        }

        if (string.IsNullOrWhiteSpace(names))
        {
            return null;
        }

        var parts = names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return [.. Directory.GetFiles(RealProgramTheoryAttribute.Folder!, "*.fssm").Where(path => parts.Any(part => Path.GetFileName(path).Contains(part, StringComparison.Ordinal))).Order(StringComparer.Ordinal)];
    }

    internal static int Number(string variable, int fallback)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return fallback;
    }
}
