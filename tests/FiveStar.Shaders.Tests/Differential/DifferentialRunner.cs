// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;
using FiveStar.Shaders.Compilation;
using FiveStar.Shaders.Disassembly;
using FiveStar.Shaders.Dxil;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Tests.Warp;
using FiveStar.Shaders.Translation;
using FiveStar.Shaders.Translation.Stages;
using FiveStar.Shaders.Translation.Waves;

namespace FiveStar.Shaders.Tests.Differential;

/// <summary>
/// Runs a real program in the dispatch-loop and the structured control-flow form on WARP with the same synthetic
/// inputs (<see cref="SyntheticData"/>, heap indices redirected by <see cref="HeapSlots"/>, outputs captured by
/// <see cref="StageHarness"/>) and compares every output word. Translation and dxc run on the calling thread; the WARP
/// runs of all threads take turns, so several programs can be prepared at once.
/// </summary>
public sealed class DifferentialRunner
{
    private const int MeshVertexBytes = 1 << 16;
    private const int MeshIndexBytes = 1 << 14;
    // The table's t0 (the vertex-pulling VS reads it; the compute half does not).
    private const int VertexViewWords = 8;
    private const int TargetSize = 16;
    private const int DetailLength = 300;
    private const int Seeds = 3;
    private const int SeedStep = 7919;
    private const string LoopBudgetNote = "loop budget";

    /// <summary>The detail of programs not run because WARP is still busy with an earlier one.</summary>
    public const string NotRunNote = "not run: WARP stalled on";

    // WARP's shader compiler needs minutes and many GB for larger dispatch-form programs (90 KB of HLSL: over 10 min, 13 GB).
    private const int MaxSource = 64_000;

    // The structured form compiles quickly on WARP; the DXIL backend comparison takes larger programs.
    private const int MaxBackendSource = 400_000;

    /// <summary>The detail of a program whose native form exchanges nothing.</summary>
    public const string NoExchangesNote = "no wave exchanges";

    private const string ExchangesComment = "// wave exchanges: ";
    private const string NarrowerComment = "// narrower hardware waves differ: ";

    private static readonly TranslationOptions Structured = new(StructuredControlFlow: true, PinWaveSize: false, EmulateWaveSize: true);

    private static readonly TranslationOptions Dispatch = new(StructuredControlFlow: false, PinWaveSize: false, EmulateWaveSize: true);

    private readonly WarpFixture _fixture;
    private readonly ShaderWorkbench _workbench;
    private readonly string _folder;
    private readonly bool _backend;
    private readonly Lock _gpu = new();

    /// <summary>Input sets per program.</summary>
    public int InputSets { get; init; } = Seeds;

    /// <summary>Loop iterations one invocation may run before the run counts for nothing (<see cref="LoopBudget"/>).</summary>
    public int LoopSteps { get; init; } = LoopBudget.Steps;

    // The program whose run WARP did not finish; WARP cannot cancel it, so nothing else runs after it.
    private string? _stalled;

    /// <summary>
    /// Builds in <paramref name="folder"/>, whose prelude gets the same heap redirection as the programs. With
    /// <paramref name="backend"/> it compares the structured form compiled by dxc with the same form compiled by the DXIL
    /// backend (compute programs) instead of the two control-flow forms.
    /// </summary>
    public DifferentialRunner(WarpFixture fixture, string folder, bool backend)
    {
        _fixture = fixture;
        _folder = folder;
        _backend = backend;
        _workbench = new ShaderWorkbench(ShaderToolchain.Find(), folder) { Header = fixture.Workbench.Header };
        var prelude = Path.Combine(folder, RuntimeIncludes.Names[0]);
        File.WriteAllText(prelude, HeapSlots.Rewrite(RuntimeIncludes.Read(RuntimeIncludes.Names[0])));
    }

    public DifferentialOutcome Run(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var loaded = new ProgramLoader(new RdnaDecoder()).Load(path, null);

        if (loaded.Program is null)
        {
            return new DifferentialOutcome(name, "?", DifferentialVerdict.Skipped, $"load: {loaded.Status} {loaded.Reason}");
        }

        var program = loaded.Program;
        var stage = ShaderStages.ProfileName(program.Stage);

        try
        {
            return Compare(name, stage, program);
        }
        catch (UnsupportedProgramException exception)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, Cut("unsupported: " + exception.Message));
        }
        catch (NotSupportedException exception)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, Cut("harness: " + exception.Message));
        }
    }

    /// <summary>
    /// A mesh program in the form TranslationOptions.FastWaves gives it (the native form, approximate on narrower waves) against its
    /// superstep form (console results), both through the compute fallback on WARP's 4-lane waves, the narrowest there
    /// is. Skipped when fast waves leave the program as it was.
    /// </summary>
    public DifferentialOutcome RunFastWaves(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var program = new ProgramLoader(new RdnaDecoder()).Load(path, null).Program;

        if (program is null || program.Stage != ShaderStage.Mesh)
        {
            return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, "not a mesh program");
        }

        try
        {
            var fast = HlslTranslator.Translate(program, Dispatch with { FastWaves = true }).Hlsl;

            if (!fast.Contains(TranslationOptions.FastWavesComment, StringComparison.Ordinal))
            {
                return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, "not a fast-waves program");
            }

            var superstep = HlslTranslator.SuperstepVariant(program, Dispatch);

            if (superstep.Length > MaxBackendSource)
            {
                return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, $"large: {superstep.Length} characters");
            }

            var first = Prepare(name + ".fast", ShaderStage.Mesh, fast, string.Empty);
            var second = Prepare(name + ".superstep", ShaderStage.Mesh, superstep, string.Empty);

            if (first.Error is not null || second.Error is not null)
            {
                return CompileOutcome(name, "ms", first.Error, second.Error);
            }

            lock (_gpu)
            {
                if (_stalled is not null)
                {
                    return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, $"{NotRunNote} {_stalled}");
                }

                return Execute(name, "ms", first, second, StableSeed(name));
            }
        }
        catch (UnsupportedProgramException exception)
        {
            return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, Cut("unsupported: " + exception.Message));
        }
    }

    /// <summary>
    /// A mesh program whose native form exchanges wave results (Waves.AnyLaneExchange, Waves.EnteredSkips) against its
    /// superstep form (console results), both through the compute fallback. On a mismatch the detail also says whether
    /// the form with every skip exchanged and the form without shared cases agree with the superstep form.
    /// </summary>
    public DifferentialOutcome RunExchanges(string path, int maxSource)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var program = new ProgramLoader(new RdnaDecoder()).Load(path, null).Program;

        if (program is null || program.Stage != ShaderStage.Mesh)
        {
            return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, "not a mesh program");
        }

        try
        {
            var native = Native(program, enter: true, share: true);

            if (!native.Contains(ExchangesComment, StringComparison.Ordinal))
            {
                return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, NoExchangesNote);
            }

            var superstep = HlslTranslator.SuperstepVariant(program, Structured);

            if (Math.Max(native.Length, superstep.Length) > maxSource)
            {
                return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, $"large: {native.Length} and {superstep.Length} characters");
            }

            var reference = Prepare(name + ".superstep", ShaderStage.Mesh, superstep, string.Empty);
            var outcome = Against(name, reference, name + ".native", native);

            if (outcome.Verdict != DifferentialVerdict.Mismatch)
            {
                return outcome;
            }

            var exchanged = Against(name, reference, name + ".noenter", Native(program, enter: false, share: true));
            var copied = Against(name, reference, name + ".noshare", Native(program, enter: true, share: false));

            return outcome with { Detail = Cut($"{outcome.Detail} | skips exchanged: {exchanged.Verdict} | cases copied: {copied.Verdict}") };
        }
        catch (UnsupportedProgramException exception)
        {
            return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, Cut("unsupported: " + exception.Message));
        }
    }

    /// <summary>
    /// A mesh program's paired form (Waves.PairedLanes, as the loader's --paired-lanes makes it) against its superstep
    /// form (console results), both through the compute fallback; the paired form needs 32-lane hardware waves, so this
    /// runs on a GPU (FIVESTAR_TEST_ADAPTER=hardware).
    /// </summary>
    public DifferentialOutcome RunPaired(string path, int maxSource)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var program = new ProgramLoader(new RdnaDecoder()).Load(path, null).Program;

        if (program is null || program.Stage != ShaderStage.Mesh)
        {
            return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, "not a mesh program");
        }

        try
        {
            var options = FiveStar.Shaders.Compilation.CorpusOptions.DefaultTranslation;
            var paired = HlslTranslator.PairedVariant(program, options);
            var superstep = HlslTranslator.SuperstepVariant(program, options);

            if (Math.Max(paired.Length, superstep.Length) > maxSource)
            {
                return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, $"large: {paired.Length} and {superstep.Length} characters");
            }

            var reference = Prepare(name + ".superstep", ShaderStage.Mesh, superstep, string.Empty);
            var outcome = Against(name, reference, name + ".paired", paired);

            if (outcome.Verdict != DifferentialVerdict.Mismatch)
            {
                return outcome;
            }

            // Synthetic inputs can run a loop to a cap, which ends the two forms at different points: both again with
            // sixteen times the mesh caps.
            const int Wider = 16;
            var caps = FiveStar.Shaders.Translation.Core.LoopCaps.Default;
            var wide = options with { Loops = caps with { Geometry = caps.Geometry * Wider } };
            var wideReference = Prepare(name + ".superstep16", ShaderStage.Mesh, HlslTranslator.SuperstepVariant(program, wide), string.Empty);
            var again = Against(name, wideReference, name + ".paired16", HlslTranslator.PairedVariant(program, wide));

            if (again.Verdict == DifferentialVerdict.Agree)
            {
                return again with { Detail = Cut($"superstep form at its caps with the default ones ({outcome.Detail}); with 16x mesh caps {again.Detail}") };
            }

            return outcome with { Detail = Cut($"{outcome.Detail} | with 16x mesh caps: {again.Verdict} {again.Detail}") };
        }
        catch (UnsupportedProgramException exception)
        {
            return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, Cut("unsupported: " + exception.Message));
        }
    }

    /// <summary>
    /// A mesh program in the form it takes on narrower hardware waves now (its native form when the window analysis
    /// passes, else its superstep form) against the form it took before the active-lane facts (Waves.ActiveLaneFacts):
    /// that analysis's native form, or its superstep form where that analysis held it back. The same text agrees.
    /// </summary>
    public DifferentialOutcome RunAgainstEarlierAnalysis(string path, int maxSource)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var program = new ProgramLoader(new RdnaDecoder()).Load(path, null).Program;

        if (program is null || program.Stage != ShaderStage.Mesh)
        {
            return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, "not a mesh program");
        }

        try
        {
            var now = Native(program, enter: true, share: true);
            var native = !now.Contains(NarrowerComment, StringComparison.Ordinal);

            if (!native)
            {
                now = HlslTranslator.SuperstepVariant(program, Structured);
            }

            var before = EarlierForm(program);

            if (before == now)
            {
                return new DifferentialOutcome(name, "ms", DifferentialVerdict.SameText, "unchanged");
            }

            if (Math.Max(now.Length, before.Length) > maxSource)
            {
                return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, $"large: {now.Length} and {before.Length} characters");
            }

            var reference = Prepare(name + ".before", ShaderStage.Mesh, before, string.Empty);

            var outcome = Against(name, reference, name + ".now", now);
            var form = "superstep";

            if (native)
            {
                form = "native";
            }

            return outcome with { Detail = Cut($"{form}: {outcome.Detail}") };
        }
        catch (UnsupportedProgramException exception)
        {
            return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, Cut("unsupported: " + exception.Message));
        }
    }

    /// <summary>The form a mesh program took before the active-lane facts: native when that analysis passed, else superstep.</summary>
    private static string EarlierForm(ShaderProgram program)
    {
        ActiveLaneFacts.Disabled = true;

        try
        {
            var native = HlslTranslator.Translate(program, Structured).Hlsl;

            if (!native.Contains(NarrowerComment, StringComparison.Ordinal))
            {
                return native;
            }

            return HlslTranslator.SuperstepVariant(program, Structured);
        }
        finally
        {
            ActiveLaneFacts.Disabled = false;
        }
    }

    /// <summary>The structured native form, with entered skips and shared cases or without.</summary>
    private static string Native(ShaderProgram program, bool enter, bool share)
    {
        EnteredSkips.Disabled = !enter;
        StructuredBodyWriter.SharedDisabled = !share;

        try
        {
            return HlslTranslator.Translate(program, Structured).Hlsl;
        }
        finally
        {
            EnteredSkips.Disabled = false;
            StructuredBodyWriter.SharedDisabled = false;
        }
    }

    /// <summary>The superstep form <paramref name="reference"/> and <paramref name="hlsl"/> run with the same inputs.</summary>
    private DifferentialOutcome Against(string name, PreparedForm reference, string form, string hlsl)
    {
        var other = Prepare(form, ShaderStage.Mesh, hlsl, string.Empty);

        if (reference.Error is not null || other.Error is not null)
        {
            return CompileOutcome(name, "ms", reference.Error, other.Error);
        }

        lock (_gpu)
        {
            if (_stalled is not null)
            {
                return new DifferentialOutcome(name, "ms", DifferentialVerdict.Skipped, $"{NotRunNote} {_stalled}");
            }

            return Execute(name, "ms", reference, other, StableSeed(name));
        }
    }

    /// <summary>
    /// A wave64 compute program that runs in 32-lane halves (Waves.HalfLanes) against the form it ran in before on
    /// 32-lane hardware: its group-wave variant (a group of at most 64 threads) or its superstep form, both console results
    /// on any hardware wave. Skipped when the program does not run in halves.
    /// </summary>
    public DifferentialOutcome RunHalfLanes(string path)
    {
        const int OneWave = 64;
        var name = Path.GetFileNameWithoutExtension(path);
        var program = new ProgramLoader(new RdnaDecoder()).Load(path, null).Program;

        if (program is null || program.Stage != ShaderStage.Compute || program.Config.WaveSize != OneWave)
        {
            return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, "not a wave64 compute program");
        }

        try
        {
            var pinned = Structured with { PinWaveSize = true };
            var half = HlslTranslator.Translate(program, pinned).Hlsl;

            if (!half.Contains(HlslTranslator.HalfLanesDefine, StringComparison.Ordinal))
            {
                return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, "not in halves");
            }

            var reference = EarlierForm(program, pinned);
            var first = Prepare(name + ".reference", ShaderStage.Compute, reference, string.Empty, barriers: true);
            var second = Prepare(name + ".half", ShaderStage.Compute, half, string.Empty, barriers: true);

            if (first.Error is not null || second.Error is not null)
            {
                return CompileOutcome(name, "cs", first.Error, second.Error);
            }

            lock (_gpu)
            {
                if (_stalled is not null)
                {
                    return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, $"{NotRunNote} {_stalled}");
                }

                return Execute(name, "cs", first, second, StableSeed(name));
            }
        }
        catch (UnsupportedProgramException exception)
        {
            return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, Cut("unsupported: " + exception.Message));
        }
    }

    /// <summary>The form a wave64 compute program ran in on 32-lane hardware before halves: group-wave or superstep.</summary>
    private static string EarlierForm(ShaderProgram program, TranslationOptions pinned)
    {
        const int OneWave = 64;
        HalfLanes.Disabled = true;

        try
        {
            var threads = program.Config.Compute?.NumThreads;
            var group = OneWave;

            if (threads is not null)
            {
                group = threads.Value.X * threads.Value.Y * threads.Value.Z;
            }

            if (group <= OneWave)
            {
                return HlslTranslator.GroupWaveVariant(HlslTranslator.Translate(program, pinned).Hlsl);
            }

            return HlslTranslator.SuperstepVariant(program, Dispatch);
        }
        finally
        {
            HalfLanes.Disabled = false;
        }
    }

    /// <summary>
    /// A wave64 compute program's superstep form with and without the uniform wave operations (Waves.UniformWaveOperations):
    /// skipped when the rewrite leaves the form as it was.
    /// </summary>
    public DifferentialOutcome RunUniformSupersteps(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var program = new ProgramLoader(new RdnaDecoder()).Load(path, null).Program;

        if (program is null || program.Stage != ShaderStage.Compute || program.Config.WaveSize != 64)
        {
            return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, "not a wave64 compute program");
        }

        try
        {
            var rewritten = HlslTranslator.SuperstepVariant(program, Dispatch);
            string plain;
            UniformWaveOperations.Disabled = true;

            try
            {
                plain = HlslTranslator.SuperstepVariant(program, Dispatch);
            }
            finally
            {
                UniformWaveOperations.Disabled = false;
            }

            return CompareForms(name, plain, rewritten, "uniform", "no uniform wave operation", anySize: false);
        }
        catch (UnsupportedProgramException exception)
        {
            return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, Cut("unsupported: " + exception.Message));
        }
    }

    /// <summary>
    /// A wave64 compute program's superstep form with every memory access a step of its own and with memory runs
    /// (Waves.SuperstepSplitter.MemoryRuns): skipped when the two are the same text, and when the form is large unless
    /// <paramref name="anySize"/> (a program asked for by name: dxc takes minutes for it).
    /// </summary>
    public DifferentialOutcome RunMemorySteps(string path, bool anySize)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var program = new ProgramLoader(new RdnaDecoder()).Load(path, null).Program;

        if (program is null || program.Stage != ShaderStage.Compute || program.Config.WaveSize != 64)
        {
            return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, "not a wave64 compute program");
        }

        try
        {
            var rewritten = HlslTranslator.SuperstepVariant(program, Dispatch);
            string plain;
            SuperstepSplitter.PlainMemorySteps = true;

            try
            {
                plain = HlslTranslator.SuperstepVariant(program, Dispatch);
            }
            finally
            {
                SuperstepSplitter.PlainMemorySteps = false;
            }

            return CompareForms(name, plain, rewritten, "runs", "no memory steps in a row", anySize);
        }
        catch (UnsupportedProgramException exception)
        {
            return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, Cut("unsupported: " + exception.Message));
        }
    }

    /// <summary>Two forms of a compute program run with the same inputs; <paramref name="same"/> when they are one text.</summary>
    private DifferentialOutcome CompareForms(string name, string plain, string rewritten, string label, string same, bool anySize)
    {
        if (rewritten == plain)
        {
            return new DifferentialOutcome(name, "cs", DifferentialVerdict.SameText, same);
        }

        if (plain.Length > MaxBackendSource && !anySize)
        {
            return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, $"large: {plain.Length} characters");
        }

        var first = Prepare(name + ".plain", ShaderStage.Compute, plain, string.Empty, barriers: true);
        var second = Prepare($"{name}.{label}", ShaderStage.Compute, rewritten, string.Empty, barriers: true);

        if (first.Error is not null || second.Error is not null)
        {
            return CompileOutcome(name, "cs", first.Error, second.Error);
        }

        lock (_gpu)
        {
            if (_stalled is not null)
            {
                return new DifferentialOutcome(name, "cs", DifferentialVerdict.Skipped, $"{NotRunNote} {_stalled}");
            }

            return Execute(name, "cs", first, second, StableSeed(name));
        }
    }

    private DifferentialOutcome Compare(string name, string stage, ShaderProgram program)
    {
        if (_backend)
        {
            return CompareBackend(name, stage, program);
        }

        var dispatch = HlslTranslator.Translate(program, Dispatch).Hlsl;
        var structured = HlslTranslator.Translate(program, Dispatch with { StructuredControlFlow = true }).Hlsl;

        if (dispatch == structured || program.Stage == ShaderStage.Geometry)
        {
            var verdict = DifferentialVerdict.Skipped;

            if (dispatch == structured)
            {
                verdict = DifferentialVerdict.SameText;
            }

            return new DifferentialOutcome(name, stage, verdict, Cut(FallbackReason(structured)));
        }

        if (dispatch.Length > MaxSource)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, $"large: {dispatch.Length} characters");
        }

        var seed = StableSeed(name);
        var feeder = string.Empty;

        if (program.Stage == ShaderStage.Pixel)
        {
            feeder = StageHarness.PixelFeeder(dispatch, new SyntheticData(seed + 1));
        }

        var first = Prepare(name + ".dispatch", program.Stage, dispatch, feeder);
        var second = Prepare(name + ".structured", program.Stage, structured, feeder);

        if (first.Error is not null || second.Error is not null)
        {
            return CompileOutcome(name, stage, first.Error, second.Error);
        }

        lock (_gpu)
        {
            if (_stalled is not null)
            {
                return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, $"{NotRunNote} {_stalled}");
            }

            return Execute(name, stage, first, second, seed);
        }
    }

    /// <summary>
    /// The structured form through dxc and through the DXIL backend: compute programs as they are, pixel shaders in their
    /// harness (the feeder vertex shader from dxc), vertex shaders through their compute harness.
    /// </summary>
    private DifferentialOutcome CompareBackend(string name, string stage, ShaderProgram program)
    {
        var structured = HlslTranslator.Translate(program, Dispatch with { StructuredControlFlow = true }).Hlsl;

        if (program.Stage is not (ShaderStage.Compute or ShaderStage.Pixel or ShaderStage.Vertex) || structured.Length > MaxBackendSource)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, $"not compared: {stage}, {structured.Length} characters");
        }

        PreparedForm first;

        if (program.Stage == ShaderStage.Compute)
        {
            first = PrepareStructured(name + ".dxc", structured);
        }
        else
        {
            var feeder = string.Empty;

            if (program.Stage == ShaderStage.Pixel)
            {
                feeder = StageHarness.PixelFeeder(structured, new SyntheticData(StableSeed(name) + 1));
            }

            first = Prepare(name + ".dxc", program.Stage, structured, feeder);
        }

        var second = PrepareBackend(first with { Name = name + ".dxil", Shader = [] });

        if (first.Error is not null || second.Error is not null)
        {
            return CompileOutcome(name, stage, first.Error, second.Error);
        }

        lock (_gpu)
        {
            if (_stalled is not null)
            {
                return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, $"{NotRunNote} {_stalled}");
            }

            return Execute(name, stage, first, second, StableSeed(name));
        }
    }

    /// <summary>The structured compute form through dxc (a group barrier is fine outside the dispatch switch).</summary>
    private PreparedForm PrepareStructured(string name, string hlsl)
    {
        var source = LoopBudget.Insert(HeapSlots.Rewrite(hlsl), LoopSteps);

        try
        {
            return new PreparedForm(name, ShaderStage.Compute, source, "cs", _workbench.Compile(name, source, "cs"), null, 0, 0, null);
        }
        catch (InvalidOperationException exception)
        {
            return new PreparedForm(name, ShaderStage.Compute, source, "cs", [], null, 0, 0, exception.Message.Split('\n')[0]);
        }
    }

    /// <summary>The source of a dxc form (already rewritten and wrapped) compiled by the DXIL backend.</summary>
    private PreparedForm PrepareBackend(PreparedForm form)
    {
        if (form.Error is not null)
        {
            return form;
        }

        try
        {
            return form with { Shader = DxilBackend.Compile(_workbench.Header + form.Source, form.Profile, include => File.ReadAllText(Path.Combine(_folder, include))) };
        }
        catch (DxilBackendException exception)
        {
            return form with { Error = "dxil backend: " + exception.Message };
        }
    }

    /// <summary>Runs both forms with each of <see cref="Seeds"/> input sets; the first seed that differs decides.</summary>
    private DifferentialOutcome Execute(string name, string stage, PreparedForm dispatch, PreparedForm structured, int seed)
    {
        var clock = Stopwatch.StartNew();
        var (written, exhausted) = (0, 0);

        for (var index = 0; index < InputSets; index++)
        {
            var outcome = ExecuteSeed(name, stage, dispatch, structured, seed + (index * SeedStep));

            if (outcome.Verdict == DifferentialVerdict.Skipped && outcome.Detail == LoopBudgetNote)
            {
                exhausted++;

                continue;
            }

            if (outcome.Verdict != DifferentialVerdict.Agree)
            {
                return outcome;
            }

            written += int.Parse(outcome.Detail, CultureInfo.InvariantCulture);
        }

        var timing = string.Create(CultureInfo.InvariantCulture, $"WARP {clock.ElapsedMilliseconds} ms");

        if (exhausted == InputSets)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, $"{LoopBudgetNote}; {timing}");
        }

        var detail = string.Create(CultureInfo.InvariantCulture, $"{written} words written, {InputSets - exhausted} input sets; {timing}");

        return new DifferentialOutcome(name, stage, DifferentialVerdict.Agree, detail);
    }

    /// <summary>One input set: Agree with the written word count as detail, or the verdict that ends the comparison.</summary>
    private DifferentialOutcome ExecuteSeed(string name, string stage, PreparedForm dispatch, PreparedForm structured, int seed)
    {
        var (dispatchResult, dispatchError) = Launch(dispatch, seed);
        (WarpResult? Result, string? Error) second = (null, null);

        if (!IsStall(dispatchError))
        {
            second = Launch(structured, seed);
        }

        var (structuredResult, structuredError) = second;

        if (dispatchError is not null || structuredError is not null)
        {
            return RunFailure(name, stage, dispatchError, structuredError);
        }

        if (dispatchResult!.Buffers[LoopBudget.FlagSlot][0] != 0 || structuredResult!.Buffers[LoopBudget.FlagSlot][0] != 0)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, LoopBudgetNote);
        }

        var difference = OutputComparison.Describe(dispatchResult, structuredResult);

        if (difference is null)
        {
            var written = OutputComparison.Written(dispatchResult, new SyntheticData(seed).Bindings([]));

            return new DifferentialOutcome(name, stage, DifferentialVerdict.Agree, written.ToString(CultureInfo.InvariantCulture));
        }

        // A race (LDS shared across WARP's 4-lane waves without a barrier) shows as a form that differs from itself.
        var (dispatchAgain, _) = Launch(dispatch, seed);
        var (structuredAgain, _) = Launch(structured, seed);

        if (dispatchAgain is null || structuredAgain is null
            || OutputComparison.Describe(dispatchResult, dispatchAgain) is not null
            || OutputComparison.Describe(structuredResult, structuredAgain) is not null)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Nondeterministic, Cut(difference));
        }

        if (AgreeStrict(dispatch, structured, seed))
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.FastMath, Cut($"seed {seed}: {difference}"));
        }

        return new DifferentialOutcome(name, stage, DifferentialVerdict.Mismatch, Cut($"seed {seed}: {difference}"));
    }

    /// <summary>A run that did not finish: a WARP stall stops all later runs; one form failing alone is a mismatch.</summary>
    private DifferentialOutcome RunFailure(string name, string stage, string? dispatchError, string? structuredError)
    {
        if (IsStall(dispatchError) || IsStall(structuredError))
        {
            _stalled = name;

            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, Cut($"WARP stalled: dispatch {dispatchError ?? "ok"}; structured {structuredError ?? "not run"}"));
        }

        if (dispatchError is not null && structuredError is not null)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, Cut($"run: {dispatchError}"));
        }

        return new DifferentialOutcome(name, stage, DifferentialVerdict.Mismatch, Cut($"run: dispatch {dispatchError ?? "ok"}; structured {structuredError ?? "ok"}"));
    }

    /// <summary>Whether the forms agree once both are compiled with IEEE strictness (dxc -Gis).</summary>
    private bool AgreeStrict(PreparedForm dispatch, PreparedForm structured, int seed)
    {
        try
        {
            var first = dispatch with { Shader = _workbench.CompileStrict(dispatch.Name, dispatch.Source, dispatch.Profile) };
            var second = structured;

            if (!_backend)
            {
                second = structured with { Shader = _workbench.CompileStrict(structured.Name, structured.Source, structured.Profile) };
            }

            var (firstResult, _) = Launch(first, seed);
            var (secondResult, _) = Launch(second, seed);

            return firstResult is not null && secondResult is not null && OutputComparison.Describe(firstResult, secondResult) is null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // barriers: a compute program's group barriers are its superstep rounds, kept (WARP compiles that form).
    private PreparedForm Prepare(string name, ShaderStage stage, string hlsl, string feeder, bool barriers = false)
    {
        var rewritten = LoopBudget.Insert(HeapSlots.Rewrite(hlsl), LoopSteps);
        var failed = new PreparedForm(name, stage, string.Empty, string.Empty, [], null, 0, 0, null);

        try
        {
            var form = Wrap(name, stage, rewritten, barriers);
            byte[]? feederShader = null;

            if (stage == ShaderStage.Pixel)
            {
                feederShader = _workbench.Compile(name + ".feeder", feeder, "vs");
            }

            return form with { Shader = _workbench.Compile(name, form.Source, form.Profile), Feeder = feederShader };
        }
        catch (UnsupportedProgramException exception)
        {
            return failed with { Error = exception.Message };
        }
        catch (InvalidOperationException exception)
        {
            return failed with { Error = exception.Message.Split('\n')[0] };
        }
    }

    /// <summary>The program inside its stage harness, not compiled yet.</summary>
    private static PreparedForm Wrap(string name, ShaderStage stage, string rewritten, bool barriers)
    {
        if (stage == ShaderStage.Compute && barriers)
        {
            return new PreparedForm(name, stage, rewritten, "cs", [], null, 0, 0, null);
        }

        switch (stage)
        {
            case ShaderStage.Pixel:
                var (pixel, targets) = StageHarness.Pixel(rewritten);

                return new PreparedForm(name, stage, pixel, "ps", [], null, targets, 0, null);
            case ShaderStage.Vertex:
                return new PreparedForm(name, stage, StageHarness.Vertex(rewritten), "cs", [], null, 0, StageHarness.VertexBytes(rewritten), null);
            case ShaderStage.Mesh:
                var (compute, _) = MeshComputeFallback.Rewrite(rewritten);

                return new PreparedForm(name, stage, compute, "cs", [], null, 0, 0, null);
            default:
                return new PreparedForm(name, stage, ComputeSource(rewritten), "cs", [], null, 0, 0, null);
        }
    }

    /// <summary>
    /// A compute program as it is, unless it has a group barrier: WARP's shader compiler crashes on a barrier inside the
    /// dispatch switch (and the group-wave variant, which would keep 4-lane waves from splitting the console wave, puts one
    /// in every wave operation).
    /// </summary>
    private static string ComputeSource(string hlsl)
    {
        if (hlsl.Contains("GroupMemoryBarrierWithGroupSync", StringComparison.Ordinal))
        {
            throw new NotSupportedException("group barrier in the dispatch switch crashes WARP's shader compiler");
        }

        return hlsl;
    }

    private static DifferentialOutcome CompileOutcome(string name, string stage, string? dispatch, string? structured)
    {
        if (dispatch is not null && structured is not null)
        {
            return new DifferentialOutcome(name, stage, DifferentialVerdict.Skipped, Cut($"build: {dispatch}"));
        }

        return new DifferentialOutcome(name, stage, DifferentialVerdict.Mismatch, Cut($"build: dispatch {dispatch ?? "ok"}; structured {structured ?? "ok"}"));
    }

    private (WarpResult? Result, string? Error) Launch(PreparedForm form, int seed)
    {
        var data = new SyntheticData(seed);

        try
        {
            return (Job(form, data), null);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or SharpGen.Runtime.SharpGenException)
        {
            return (null, exception.GetType().Name + ": " + exception.Message.Split('\n')[0]);
        }
    }

    private WarpResult Job(PreparedForm form, SyntheticData data)
    {
        var runner = _fixture.Runner;

        switch (form.Stage)
        {
            case ShaderStage.Pixel:
                var framebuffer = Framebuffer.Fullscreen(form.Targets, TargetSize, TargetSize, isFloat: false);

                return runner.Graphics(new GraphicsJob(form.Feeder!, form.Shader, framebuffer, data.Bindings([])));
            case ShaderStage.Vertex:
                BufferResource[] output = [new(HeapSlots.VertexOutput, new uint[Math.Max(1, form.OutputBytes / 4)], Writable: true)];

                return runner.Compute(new ComputeJob(form.Shader, 1, 1, 1, data.Bindings(output)));
            case ShaderStage.Mesh:
                BufferResource[] fallback =
                [
                    new(HeapSlots.FallbackTable, new uint[MeshVertexBytes / 4], Writable: true),
                    new(HeapSlots.FallbackTable + 1, new uint[MeshIndexBytes / 4], Writable: true),
                    new(HeapSlots.FallbackTable + 2, [0, 1, 0, 0, 0, 0, 0, 0], Writable: true),
                    new(HeapSlots.FallbackTable + 3, new uint[VertexViewWords], Writable: false),
                ];

                return runner.Compute(new ComputeJob(form.Shader, 1, 1, 1, data.Bindings(fallback)) { FallbackTable = HeapSlots.FallbackTable });
            default:
                return runner.Compute(new ComputeJob(form.Shader, 1, 1, 1, data.Bindings([])));
        }
    }

    private static bool IsStall(string? error)
    {
        return error is not null && error.StartsWith(nameof(TimeoutException), StringComparison.Ordinal);
    }

    /// <summary>Why the structured form kept the dispatch loop, from its comment, or "identical".</summary>
    private static string FallbackReason(string hlsl)
    {
        const string Comment = "// control flow: dispatch loop (";

        var start = hlsl.IndexOf(Comment, StringComparison.Ordinal);

        if (start < 0)
        {
            return "identical";
        }

        var end = hlsl.IndexOf(')', start + Comment.Length);

        return hlsl[(start + Comment.Length)..end];
    }

    private static int StableSeed(string name)
    {
        var hash = 17;

        foreach (var character in name)
        {
            hash = unchecked((hash * 31) + character);
        }

        return hash;
    }

    private static string Cut(string text)
    {
        if (text.Length <= DetailLength)
        {
            return text;
        }

        return text[..DetailLength];
    }
}
