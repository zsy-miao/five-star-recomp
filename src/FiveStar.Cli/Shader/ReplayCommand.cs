// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Graphics;
using FiveStar.Graphics.Replay;

namespace FiveStar.Cli.Shader;

/// <summary>
/// <c>fivestar shader replay &lt;capture&gt;</c>: runs a dispatch the loader captured (<c>--capture-dispatch</c>) on a
/// fresh device with the captured program or a candidate, compares every resource it writes with the captured output
/// and times it with GPU timestamps (docs/loader.md, Dispatch capture).
/// </summary>
internal static class ReplayCommand
{
    private const int Success = 0;
    private const int Different = 1;

    /// <summary>The device refused the candidate's pipeline: nothing ran.</summary>
    private const int Refused = 2;
    private const int DefaultRuns = 10;
    private const int DefaultShown = 8;
    private const string DebugLayerFlag = "debug-layer";
    private const string GroupWaveFlag = "group-wave";
    private const string Warp = "warp";
    private const string Hardware = "hardware";
    private const string CurrentTranslator = "current";
    private const string SavedExtension = ".bin";
    private const string VideoMemory = "video";
    private const string SystemMemory = "system";
    private const int TwoBarriers = 2;
    private const string NativeForm = "native";
    private const string SuperstepForm = "superstep";
    private const string PairedForm = "paired";

    public static int Run(IReadOnlyList<string> args)
    {
        var arguments = new CommandArguments(args, new HashSet<string> { DebugLayerFlag, GroupWaveFlag });

        if (arguments.Positional.Count != 1)
        {
            throw new ArgumentException("replay <capture folder> [--adapter hardware|warp|<index>] [--hlsl <file> | --translator current] [--runs N] [--tolerance F] [--shown N] [--backend hlsl|dxil|dxil-only] [--debug-layer] [--group-wave] [--save-outputs <dir>] [--expected <dir>] [--game-memory video|system] [--bench N] [--mesh-form native|superstep|paired] [--repeat N]");
        }

        var folder = new CaptureFolder(arguments.Positional[0]);
        var capture = folder.Read();

        using var device = Device(arguments.Option("adapter") ?? Hardware, arguments.Flag(DebugLayerFlag));
        var candidate = Candidate(arguments, folder, capture, device.WaveLaneCountMax);

        try
        {
            return Run(arguments, device, folder, capture, candidate);
        }
        catch (ReplayPipelineException exception)
        {
            Console.Error.WriteLine($"{capture.Program.Name} on {device.AdapterName}: {candidate.Source}: {exception.Message}");

            return Refused;
        }
    }

    private static int Run(CommandArguments arguments, GpuDevice device, CaptureFolder folder, DispatchCapture capture, ReplayCandidate candidate)
    {
        var tolerance = Tolerance(arguments.Option("tolerance"));
        var import = ImportGameMemory(arguments.Option("game-memory"));
        var bench = arguments.IntegerOption("bench");
        var repeat = arguments.IntegerOption("repeat");

        if (repeat is not null && ReplayRepeat.Run(device, folder, capture, candidate, repeat.Value, import))
        {
            return Success;
        }

        if (repeat is not null)
        {
            return Different;
        }

        if (bench is not null)
        {
            Bench(device, folder, capture, candidate, bench.Value, arguments.IntegerOption("runs") ?? DefaultRuns, import);

            return Success;
        }

        var report = Replay(device, folder, capture, candidate, arguments.IntegerOption("runs") ?? DefaultRuns, tolerance, arguments.IntegerOption("shown") ?? DefaultShown, arguments.Option("expected"), import);
        Print(capture, candidate, device, report, import);
        SaveOutputs(arguments.Option("save-outputs"), report.Outcome);

        if (report.Differences.All(difference => difference.Same))
        {
            return Success;
        }

        return Different;
    }

    /// <summary>
    /// Runs <paramref name="candidate"/> over the capture and compares each output with its reference: the captured
    /// output, or the <c>&lt;resource&gt;.bin</c> files an earlier replay saved in <paramref name="expected"/>. With
    /// <paramref name="importGameMemory"/> the captured game memory is in imported system memory, as in the game.
    /// </summary>
    internal static ReplayReport Replay(GpuDevice device, CaptureFolder folder, DispatchCapture capture, ReplayCandidate candidate, int runs, float? tolerance, int shown, string? expected = null, bool importGameMemory = false)
    {
        ReplayOutcome outcome;

        try
        {
            outcome = new DispatchReplay(device.Device) { ImportGameMemory = importGameMemory }.Run(folder, capture, candidate.Dxil, runs);
        }
        catch (InvalidOperationException)
        {
            // The debug layer's messages say what removed the device; they would be lost with the exception.
            foreach (var error in device.TakeErrors())
            {
                Console.Error.WriteLine($"  debug layer: {error}");
            }

            throw;
        }

        var differences = new List<OutputDifference>();

        // A mesh draw's outputs have no captured reference: compared with another form's saved outputs only.
        foreach (var resource in capture.Resources.Where(resource => resource.Output is not null || (resource.MeshOutput && expected is not null)))
        {
            var reference = expected is null ? folder.ReadFile(resource.Output!) : File.ReadAllBytes(Path.Combine(expected, resource.Id + SavedExtension));
            differences.Add(OutputComparison.Compare(resource, reference, outcome.Outputs[resource.Id], tolerance, shown));
        }

        return new ReplayReport(outcome, differences, device.TakeErrors());
    }

    /// <summary>
    /// <c>--bench N</c>: the dispatch N times in one list per row, each row adding one thing the frame records around
    /// a dispatch; microseconds per dispatch, the median over the runs.
    /// </summary>
    private static void Bench(GpuDevice device, CaptureFolder folder, DispatchCapture capture, ReplayCandidate candidate, int repeat, int runs, bool imported)
    {
        ReplayBench[] rows =
        [
            new("one dispatch alone", 1, 1, Rebind: false, StampEach: false),
            new("back to back, no barrier", repeat, 0, Rebind: false, StampEach: false),
            new("a UAV barrier after each", repeat, 1, Rebind: false, StampEach: false),
            new("two UAV barriers after each", repeat, TwoBarriers, Rebind: false, StampEach: false),
            new("UAV barrier, heaps and roots set again", repeat, 1, Rebind: true, StampEach: false),
            new("UAV barrier, a timestamp after each", repeat, 1, Rebind: false, StampEach: true),
            new("UAV barrier, rebind and timestamp", repeat, 1, Rebind: true, StampEach: true),
        ];

        var memory = imported ? SystemMemory : VideoMemory;
        Console.WriteLine($"{capture.Program.Name} on {device.AdapterName}: {capture.Dispatches.Count} dispatch(es) per copy, game memory in {memory} memory");
        var replay = new DispatchReplay(device.Device) { ImportGameMemory = imported };

        foreach (var row in rows)
        {
            double perDispatch = replay.Bench(folder, capture, candidate.Dxil, row, runs);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {row.Name} (x{row.Repeat}): {perDispatch:F2} us per dispatch"));
        }
    }

    /// <summary>The first run's outputs as <c>&lt;resource&gt;.bin</c> in <paramref name="directory"/>, for <c>--expected</c>.</summary>
    private static void SaveOutputs(string? directory, ReplayOutcome outcome)
    {
        if (directory is null)
        {
            return;
        }

        Directory.CreateDirectory(directory);

        foreach (var (id, bytes) in outcome.Outputs)
        {
            File.WriteAllBytes(Path.Combine(directory, id + SavedExtension), bytes);
        }
    }

    private static ReplayCandidate Candidate(CommandArguments arguments, CaptureFolder folder, DispatchCapture capture, int waveLaneCountMax)
    {
        var hlsl = arguments.Option("hlsl");
        var translator = arguments.Option("translator");

        if (hlsl is not null && translator is not null)
        {
            throw new ArgumentException("--hlsl and --translator name two candidates; give one");
        }

        if (hlsl is not null)
        {
            return ReplayCandidate.FromHlsl(folder, capture, hlsl, ShaderTools.Backend(arguments, retry: false));
        }

        var form = arguments.Option("mesh-form");

        if (form is not null && form != NativeForm && form != SuperstepForm && form != PairedForm)
        {
            throw new ArgumentException($"--mesh-form {form}: '{NativeForm}', '{SuperstepForm}' or '{PairedForm}'");
        }

        if (translator is null)
        {
            return ReplayCandidate.Captured(folder, capture, ShaderTools.Backend(arguments, retry: false));
        }

        if (translator != CurrentTranslator)
        {
            throw new ArgumentException($"--translator {translator}: only 'current' (this build's translator)");
        }

        return ReplayCandidate.FromTranslator(folder, capture, ShaderTools.Backend(arguments, retry: false), arguments.Flag(GroupWaveFlag), waveLaneCountMax, form == SuperstepForm, form == PairedForm);
    }

    /// <summary>WARP, the first hardware adapter, or the adapter of that DXGI index.</summary>
    private static GpuDevice Device(string adapter, bool debugLayer)
    {
        if (adapter == Warp)
        {
            return GpuDevice.CreateWarp(debugLayer);
        }

        if (adapter == Hardware)
        {
            return new GpuDevice(0, debugLayer);
        }

        return new GpuDevice(int.Parse(adapter, CultureInfo.InvariantCulture), debugLayer);
    }

    /// <summary><c>--game-memory system</c> imports the captured game memory; <c>video</c>, the default, does not.</summary>
    private static bool ImportGameMemory(string? text)
    {
        if (text is null || text == VideoMemory)
        {
            return false;
        }

        if (text == SystemMemory)
        {
            return true;
        }

        throw new ArgumentException($"--game-memory {text}: '{VideoMemory}' or '{SystemMemory}'");
    }

    private static float? Tolerance(string? text)
    {
        if (text is null)
        {
            return null;
        }

        return float.Parse(text, CultureInfo.InvariantCulture);
    }

    private static void Print(DispatchCapture capture, ReplayCandidate candidate, GpuDevice device, ReplayReport report, bool imported)
    {
        var compile = candidate.CompileMilliseconds is null ? string.Empty : string.Create(CultureInfo.InvariantCulture, $", compiled in {candidate.CompileMilliseconds:F0} ms");
        var memory = VideoMemory;

        if (imported)
        {
            memory = SystemMemory;
        }

        Console.WriteLine($"{capture.Program.Name} on {device.AdapterName}: {candidate.Source}, DXIL {candidate.Dxil.Length} bytes{compile}, game memory in {memory} memory");
        var times = string.Join(" ", report.Outcome.Milliseconds.Select(time => time.ToString("F3", CultureInfo.InvariantCulture)));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"runs {report.Outcome.Milliseconds.Count}: median {report.Outcome.MedianMilliseconds:F3} ms ({times})"));

        foreach (var difference in report.Differences)
        {
            if (difference.Same)
            {
                Console.WriteLine($"  {difference.Resource}: same ({difference.Compared} bytes)");

                continue;
            }

            var offsets = string.Join(", ", difference.FirstOffsets.Select(offset => $"0x{offset:x}"));
            Console.WriteLine($"  {difference.Resource}: {difference.Differing} dwords differ of {difference.Compared} bytes, first at {offsets}");
        }

        if (report.Outcome.Outputs.TryGetValue(MeshReplayOutputs.Counts, out var counts))
        {
            Console.WriteLine($"  mesh outputs: {MeshReplayOutputs.Summary(counts)}");
        }

        foreach (var skipped in report.Outcome.Skipped)
        {
            Console.WriteLine($"  skipped: {skipped}");
        }

        foreach (var error in report.DebugErrors)
        {
            Console.WriteLine($"  debug layer: {error}");
        }
    }
}
