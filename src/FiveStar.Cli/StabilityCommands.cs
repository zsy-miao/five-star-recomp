// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Cli.Archive;
using FiveStar.Cli.Stability;

namespace FiveStar.Cli;

/// <summary>
/// <c>fivestar stability &lt;capture-dir&gt;</c>: the gate over one boot's capture folder. It reads the loader's
/// stability.json (a hard row above 0 fails, as does a boot that did not reach its end) and the runs of consecutive
/// <c>present-N.png</c> files (<see cref="FrameGate"/>), and exits 0 only when both pass.
/// </summary>
internal static class StabilityCommands
{
    private const int Pass = 0;
    private const int Fail = 1;
    private const int UsageError = 2;

    private const int DefaultBlock = 24;
    private const int DefaultHot = 12;
    private const int DefaultMaxHot = 250;
    private const int DefaultMaxHotMoving = 400;
    private const int DefaultMaxOneFrame = 74;
    private const int DefaultSkip = 4;
    private const int DefaultShortestRun = 8;
    private const int DefaultWindow = 4;

    private static readonly string[] Flags = ["--pairs"];

    public static int Run(IReadOnlyList<string> args)
    {
        var arguments = new CommandArguments(args, Flags);

        if (arguments.Positionals.Count != 1 || !Directory.Exists(arguments.Positionals[0]))
        {
            PrintHelp(Console.Error);

            return UsageError;
        }

        string folder = arguments.Positionals[0];
        string? baseline = arguments.Option("--baseline");
        string? maskFile = arguments.Option("--mask");

        if ((baseline is not null && !Directory.Exists(baseline)) || (maskFile is not null && !File.Exists(maskFile)))
        {
            Console.Error.WriteLine($"no such baseline folder or mask file: {baseline ?? maskFile}");

            return UsageError;
        }

        IEnumerable<string> regions = [];

        if (maskFile is not null)
        {
            regions = File.ReadLines(maskFile);
        }

        var mask = new FrameMask(regions);
        bool rows = CheckRows(folder, Allowed(args), Console.Out);
        bool frames = new FrameGate(Options(arguments), mask, Console.Out).Check(folder, baseline);

        if (rows && frames)
        {
            Console.Out.WriteLine("=> PASS");

            return Pass;
        }

        Console.Out.WriteLine("=> FAIL");

        return Fail;
    }

    /// <summary>
    /// <c>--allow I5,I6</c>, or <c>--allow I5 --allow I6</c>: the invariants whose hard rows do not fail the gate (a fault
    /// that is known and not fixed yet).
    /// </summary>
    private static HashSet<string> Allowed(IReadOnlyList<string> args)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "--allow")
            {
                allowed.UnionWith(args[i + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }

        return allowed;
    }

    private static FrameGateOptions Options(CommandArguments arguments)
    {
        IReadOnlySet<int>? moving = null;
        string? runs = arguments.Option("--moving");

        if (runs is not null)
        {
            moving = runs.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(run => int.Parse(run, CultureInfo.InvariantCulture)).ToHashSet();
        }

        return new FrameGateOptions(
            (int)arguments.LongOption("--block", DefaultBlock),
            arguments.LongOption("--hot", DefaultHot),
            (int)arguments.LongOption("--max-hot", DefaultMaxHot),
            arguments.LongOption("--max-one-frame", DefaultMaxOneFrame),
            (int)arguments.LongOption("--max-hot-moving", DefaultMaxHotMoving),
            (int)arguments.LongOption("--skip", DefaultSkip),
            (int)arguments.LongOption("--min-run", DefaultShortestRun),
            (int)arguments.LongOption("--window", DefaultWindow),
            moving,
            arguments.HasFlag("--pairs"));
    }

    /// <summary>The rows of the folder's stability.json: false when a hard row is above 0 or the boot did not end; true without the file.</summary>
    private static bool CheckRows(string folder, HashSet<string> allowed, TextWriter output)
    {
        string path = Path.Combine(folder, StabilityRows.FileName);

        if (!File.Exists(path))
        {
            output.WriteLine($"rows: no {StabilityRows.FileName} in {folder}, not checked");

            return true;
        }

        var report = StabilityRows.Read(path);
        var failed = report.Rows.Where(row => row.Fails && !allowed.Contains(row.Invariant)).ToList();

        foreach (var row in report.Rows.Where(row => row.Fails && allowed.Contains(row.Invariant)))
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"allowed {row.Invariant} {row.Name} {row.Count}"));
        }

        foreach (var row in failed)
        {
            string detail = row.Detail is null ? string.Empty : $" ({row.Detail})";
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"FAIL {row.Invariant} {row.Name} {row.Count}{detail}"));
        }

        if (!report.Ended)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"FAIL the boot did not reach its end (last sample at present {report.Presents})"));
        }

        int hard = report.Rows.Count(row => row.Hard && row.Count is not null);
        int uncounted = report.Rows.Count(row => row.Count is null);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rows: {report.Presents} presents, {hard} hard rows counted, {failed.Count} above 0, {uncounted} rows not counted"));

        return failed.Count == 0 && report.Ended;
    }

    private static void PrintHelp(TextWriter output)
    {
        output.WriteLine("fivestar stability <capture-dir> [--baseline <dir>] [--mask <file>] [options]");
        output.WriteLine("  the gate over a boot's capture folder (the loader's --capture-dir): exit code 0 when every hard row of its");
        output.WriteLine("  stability.json is 0, the boot reached its end and no pair of compared frames has too many hot blocks; 1 otherwise");
        output.WriteLine("  --baseline <dir>   the capture folder of an accepted boot: the runs whose scene moves are compared with its");
        output.WriteLine("                     runs instead of frame to frame; --window <n>: the baseline frames tried around each (4)");

        output.WriteLine("  --moving <n,...>   the runs whose scene moves (1 is the first; default: every run with a baseline, else");
        output.WriteLine("                     none); without a baseline they are not checked");
        output.WriteLine("  --allow <I5,...>   invariants whose hard rows do not fail: a known fault that is not fixed yet");
        output.WriteLine("  --mask <file>      rectangles left out, one a line: x y width height in pixels (# starts a comment)");
        output.WriteLine("  --block <n>        the block size in pixels (24); --hot <n>: a block is hot above this mean difference (12)");
        output.WriteLine("  --max-hot <n>      hot blocks a pair of consecutive frames may have (250); --max-hot-moving <n>: a frame");

        output.WriteLine("                     against its baseline frame (400); --skip <n>: frames left out at the start of a run (4)");
        output.WriteLine("  --max-one-frame <n>  the most a block of a frame may differ from both neighbour frames beyond what those");
        output.WriteLine("                     differ from each other (74): a band or a spike that shows for one present, mask or not");
        output.WriteLine("  --min-run <n>      the shortest run of consecutive presents compared (8); --pairs: print every pair");
    }
}
