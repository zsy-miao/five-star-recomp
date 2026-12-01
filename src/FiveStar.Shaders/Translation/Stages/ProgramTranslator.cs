// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;
using FiveStar.Shaders.Disassembly;
using FiveStar.Shaders.Translation.Core;
using FiveStar.Shaders.Translation.Waves;

namespace FiveStar.Shaders.Translation.Stages;

/// <summary>Translates one instruction stream of a program into a complete HLSL program.</summary>
internal static partial class ProgramTranslator
{
    private const int Wave32 = 32;

    /// <summary>The most branches one program adds to its any-lane exchanges for exchanges on a window's own path.</summary>
    private const int MaxWidenings = 64;

    /// <summary>The most translations one widening runs: its widenings and the rounds that exchange entered skips refused.</summary>
    private const int MaxRounds = 128;

    /// <summary>
    /// The most any-lane exchanges a program keeps; one with more keeps its whole-wave form. NVIDIA's compiler took
    /// 126 s on a pipeline of MS_VS_Transform_e74ae427 with 100 and did not end in 6 minutes (17 GB) on one with 120,
    /// which held the game's lighting pipelines behind it (boot w410); none of 48 or fewer took 20 s.
    /// </summary>
    private const int MaxAnyLaneExchanges = 48;
    private const int Hex = 16;

    /// <summary>Translates <paramref name="instructions"/> as <paramref name="stage"/>; a copy shader is emitted as a function.</summary>
    public static string Translate(
        ShaderProgram program, IReadOnlyList<Instruction> instructions, ShaderStage stage, bool copyShader, TranslationOptions options)
    {
        // Compute programs pin their wave size instead; geometry programs run one lane per HLSL invocation.
        var emulate = options.EmulateWaveSize && !copyShader && stage is ShaderStage.Pixel or ShaderStage.Vertex or ShaderStage.Mesh;

        return Emit(coherent => new TranslationState(program, instructions, stage, copyShader) { EmulateWaves = emulate, PinsWaves = options.PinWaveSize, FastWaves = options.FastWaves, TypedImageViews = options.TypedImageViews, SharedExponentSamples = options.SharedExponentSamples, MeshPayload = options.MeshPayload, Coherent = coherent, Loops = options.Loops ?? LoopCaps.Default }, options);
    }

    /// <summary>
    /// The superstep form of a mesh or compute program (see Waves.SuperstepSplitter): console results on any hardware
    /// wave.
    /// </summary>
    public static string TranslateSupersteps(ShaderProgram program, TranslationOptions options)
    {
        return Emit(
            coherent => new TranslationState(program, program.Instructions, program.Stage, false)
            {
                EmulateWaves = true, Supersteps = true, SuperstepCarry = options.SuperstepCarry, Coherent = coherent,
                Loops = options.Loops ?? LoopCaps.Default, RoundsPerStop = options.RoundsPerStop, TypedImageViews = options.TypedImageViews, SharedExponentSamples = options.SharedExponentSamples, MeshPayload = options.MeshPayload,
            },
            options with { StructuredControlFlow = false });
    }

    private static string Emit(Func<IReadOnlySet<RegisterKey>, TranslationState> create, TranslationOptions options)
    {
        // Mask tracking follows emission order, not paths: a register that is a lane mask on one path and an integer on
        // another is read in whichever form the last emitted write left. A first translation finds those registers; the
        // second keeps them in their integer variables, which every mask write also sets (OperandAccess.ShadowInteger).
        var state = create(new HashSet<RegisterKey>());
        Run(state);
        var candidates = state.MasksEver
            .Where(key => key != SpecialRegisters.Exec)
            .Where(key => state.IntegerUses.Contains(key) || (state.IsWave64 && state.IntegerUses.Contains(key.Plus(1))))
            .ToHashSet();
        var mixed = MaskFormAnalysis.Mixed(state, candidates);

        if (mixed.Count > 0)
        {
            state = create(mixed);
            Run(state);
        }

        state = Exchanged(state, () => create(mixed), options.AnyLaneExchange);

        if (state.Supersteps)
        {
            // Every wave operation is a group round in this form: those whose result every lane already holds, and
            // then those whose result nothing reads, go first.
            if (state.Stage is ShaderStage.Mesh or ShaderStage.Compute)
            {
                UniformWaveOperations.Rewrite(state.Blocks, state.Prologue, state.MeshThreads);
            }

            DeadWaveOperations.Remove(state.Blocks, SuperstepWriter.Pinned(state, new MeshDeclarations(state)), wave32: state.Config.WaveSize == Wave32);
            var splitter = new SuperstepSplitter { MemoryRuns = state.Stage == ShaderStage.Compute };
            var blocks = splitter.Split(state.Blocks);

            state.Blocks.Clear();
            state.Blocks.AddRange(blocks);
            state.Hoisted.AddRange(splitter.Hoisted);
            state.SuperstepValues = splitter.UsesValues;
        }
        else if (!state.IsCopyShader)
        {
            if (state.Stage == ShaderStage.Mesh && state.EmulateWaves)
            {
                // The emulated readfirstlane is a ballot and a lane read, an emulated any a wave reduction: those whose
                // result every lane already holds are their operand here too (no skips: a branch costs less than the path).
                UniformWaveOperations.RewriteValues(state.Blocks, state.Prologue, state.MeshThreads);
            }

            // dxc keeps a wave operation whose result is unused (WaveActiveBallot is not dead code to it): the ballots
            // into SGPR halves that nothing reads cost a ballot and the lane-origin arithmetic each.
            DeadWaveOperations.Remove(state.Blocks, SuperstepWriter.Pinned(state, new MeshDeclarations(state)), ownBits: state.Stage != ShaderStage.Pixel, wave32: state.Config.WaveSize == Wave32);
            WaveForm(state);
        }

        var mesh = new MeshDeclarations(state);
        var body = new BodyWriter(state, mesh, new StructuredBodyWriter(state), options.StructuredControlFlow);
        var emitter = new ProgramEmitter(state, new OutputWriter(state), mesh, body);

        return emitter.Emit();
    }

    /// <summary>
    /// A two-phase mesh program the window analysis holds back on narrower hardware waves: translated again with the
    /// readfirstlanes of per-lane values exchanged through groupshared memory and the thread id read directly
    /// (Waves.FirstLaneExchange); then with its waterfall loops run once per lane (Waves.WaterfallLoops, their
    /// readfirstlanes not exchanged); then with its branches on "any lane" of a mask exchanged (Waves.AnyLaneExchange);
    /// then with both. The first form the analysis passes with every exchange where all windows of a console wave meet it
    /// in one round is kept: each step costs more at run time (a group barrier per exchange), so a program that passes
    /// earlier keeps the cheaper form.
    /// </summary>
    private static TranslationState Exchanged(TranslationState state, Func<TranslationState> create, bool anyLaneExchange)
    {
        if (!FirstLaneExchange.Applies(state) || new WindowAnalysis(state.Blocks, state.Prologue, state.MeshThreads).Check() is null)
        {
            return state;
        }

        var (sites, direct) = FirstLaneExchange.Sites(state);
        var none = new Dictionary<long, int>();

        if (sites.Count + direct.Count > 0 && Retranslated(create, new ExchangeSites(sites, direct, none), waterfalls: false) is TranslationState exchanged)
        {
            return exchanged;
        }

        // The readfirstlanes of a waterfall loop take no first-lane exchange when the loop is rewritten.
        var loops = WaterfallLoops.Loops(state.Blocks);
        var outside = Outside(sites, loops, state.Blocks);

        if (loops.Count > 0 && Retranslated(create, new ExchangeSites(outside, direct, none), waterfalls: true) is TranslationState waterfalls)
        {
            return waterfalls;
        }

        if (!anyLaneExchange)
        {
            return state;
        }

        var any = AnyLaneExchange.Sites(state.Blocks, state.Prologue, state.MeshThreads, state.Instructions);
        var rewritten = new List<CodeBlock>(state.Blocks);
        WaterfallLoops.Rewrite(rewritten);
        var anyAfterWaterfalls = AnyLaneExchange.Sites(rewritten, state.Prologue, state.MeshThreads, state.Instructions);

        if (any.Count > 0 && Widened(create, state.Instructions, new ExchangeSites(sites, direct, any), waterfalls: false) is TranslationState anyLane)
        {
            return anyLane;
        }

        if (loops.Count > 0 && anyAfterWaterfalls.Count > 0)
        {
            return Widened(create, state.Instructions, new ExchangeSites(outside, direct, anyAfterWaterfalls), waterfalls: true) ?? state;
        }

        return state;
    }

    /// <summary>
    /// The program translated again with <paramref name="exchanges"/>, first with the skips among them entered by every
    /// thread instead (Waves.EnteredSkips: no group barrier), else all exchanged (<see cref="Widening"/>).
    /// </summary>
    private static TranslationState? Widened(Func<TranslationState> create, IReadOnlyList<Instruction> instructions, ExchangeSites exchanges, bool waterfalls)
    {
        var entered = EnteredSkips.Candidates(exchanges.AnyLane.Keys, instructions);
        var any = Numbered(exchanges.AnyLane.Keys.Where(site => !entered.Contains(site)));

        if (entered.Count > 0 && Widening(create, instructions, exchanges with { AnyLane = any, Entered = entered }, waterfalls, enter: true) is TranslationState fewer)
        {
            return fewer;
        }

        return Widening(create, instructions, exchanges, waterfalls, enter: false);
    }

    /// <summary>
    /// The program translated again with <paramref name="exchanges"/>; while the analysis then finds an exchange on a
    /// path only a window takes (a branch on "any lane" of a mask, such as s_cbranch_execz, that it otherwise leaves to
    /// each window), with that branch exchanged as well (Waves.AnyLaneExchange.Enclosing), or entered when it is a skip
    /// and <paramref name="enter"/>. A pass with an entered skip a console wave without active lanes may not enter
    /// (Waves.EnteredSkips.Refused) exchanges it and goes on. Null when it does not pass or would take more than
    /// <see cref="MaxAnyLaneExchanges"/>.
    /// </summary>
    private static TranslationState? Widening(Func<TranslationState> create, IReadOnlyList<Instruction> instructions, ExchangeSites exchanges, bool waterfalls, bool enter)
    {
        var any = new Dictionary<long, int>(exchanges.AnyLane);
        var entered = new HashSet<long>(exchanges.Entered);
        var refused = new HashSet<long>();

        for (var round = 0; round < MaxRounds && any.Count <= MaxAnyLaneExchanges; round++)
        {
            var (again, passes, why) = Attempt(create, exchanges with { AnyLane = new Dictionary<long, int>(any), Entered = new HashSet<long>(entered) }, waterfalls);

            if (passes)
            {
                var refusing = EnteredSkips.Refused(again.Blocks, again.Prologue, again.MeshThreads, again.Instructions, entered);

                if (refusing.Count == 0)
                {
                    return again;
                }

                foreach (var skip in refusing.Order())
                {
                    entered.Remove(skip);
                    refused.Add(skip);
                    any[skip] = any.Count;
                }

                continue;
            }

            if ((Enclosing(again, why) ?? Undecided(again, why)) is not long site || any.ContainsKey(site) || entered.Contains(site))
            {
                return null;
            }

            if (enter && !refused.Contains(site) && EnteredSkips.IsSkip(site, instructions))
            {
                entered.Add(site);
            }
            else
            {
                any[site] = any.Count;
            }
        }

        return null;
    }

    /// <summary>The branch enclosing the path with a yield only a window takes that <paramref name="why"/> names, if any.</summary>
    private static long? Enclosing(TranslationState again, string? why)
    {
        var path = BarrierPathPattern().Match(why ?? string.Empty);

        if (!path.Success)
        {
            return null;
        }

        var start = Convert.ToInt64(path.Groups["start"].Value, Hex);

        return AnyLaneExchange.Enclosing(again.Blocks, again.Prologue, again.MeshThreads, again.Instructions, start);
    }

    /// <summary>
    /// The branch on "any lane" that <paramref name="why"/> names when its mask's bits are the console's once the other
    /// exchanges are in: a mask made where windows took different paths is not exact before those paths are exchanged,
    /// so the first sites miss it.
    /// </summary>
    private static long? Undecided(TranslationState again, string? why)
    {
        var branch = AnyBranchPattern().Match(why ?? string.Empty);

        if (ActiveLaneFacts.Disabled || !branch.Success)
        {
            return null;
        }

        var block = Convert.ToInt64(branch.Groups["block"].Value, Hex);

        return AnyLaneExchange.At(again.Blocks, again.Prologue, again.MeshThreads, again.Instructions, block);
    }

    /// <summary>The branch addresses as exchange sites, numbered from 0 in their order.</summary>
    private static Dictionary<long, int> Numbered(IEnumerable<long> branches)
    {
        var sites = new Dictionary<long, int>();

        foreach (var branch in branches.Order())
        {
            sites[branch] = sites.Count;
        }

        return sites;
    }

    /// <summary>The first-lane sites outside the blocks at <paramref name="loops"/>, numbered again from 0.</summary>
    private static Dictionary<long, int> Outside(Dictionary<long, int> sites, HashSet<long> loops, List<CodeBlock> blocks)
    {
        var starts = blocks.Select(block => (long)block.Address).Order().ToList();
        var inside = loops.Select(loop => (Start: loop, End: starts.FirstOrDefault(start => start > loop, long.MaxValue))).ToList();
        var kept = sites.Keys.Where(address => !inside.Any(range => address >= range.Start && address < range.End)).Order();
        var outside = new Dictionary<long, int>();

        foreach (var address in kept)
        {
            outside[address] = outside.Count;
        }

        return outside;
    }

    /// <summary>
    /// The program translated again with <paramref name="exchanges"/> (and its waterfall loops rewritten), or null when it
    /// changes nothing or the analysis then holds it back.
    /// </summary>
    private static TranslationState? Retranslated(Func<TranslationState> create, ExchangeSites exchanges, bool waterfalls)
    {
        var (again, passes, _) = Attempt(create, exchanges, waterfalls);

        if (passes)
        {
            return again;
        }

        return null;
    }

    /// <summary>The program translated again with <paramref name="exchanges"/>, whether it passes, and why the analysis holds it back.</summary>
    private static (TranslationState Again, bool Passes, string? Why) Attempt(Func<TranslationState> create, ExchangeSites exchanges, bool waterfalls)
    {
        var again = create();
        again.FirstLaneExchanges = exchanges.FirstLane;
        again.FirstLaneDirect = exchanges.Direct;
        again.AnyLaneExchanges = exchanges.AnyLane;
        again.EnteredSkips = exchanges.Entered;
        Run(again);

        if (waterfalls)
        {
            again.WaterfallLoopsRun = WaterfallLoops.Rewrite(again.Blocks);
        }

        if (waterfalls && again.WaterfallLoopsRun == 0)
        {
            return (again, false, null);
        }

        var analysis = new WindowAnalysis(again.Blocks, again.Prologue, again.MeshThreads);
        var why = analysis.Check();
        var passes = why is null && FirstLaneExchange.Converged(again, analysis);

        if (passes)
        {
            return (again, true, null);
        }

        return (again, false, why);
    }

    [GeneratedRegex(@"^0x[0-9a-fA-F]+: the path from 0x(?<start>[0-9a-fA-F]+) has a barrier the console wave does not run")]
    private static partial Regex BarrierPathPattern();

    [GeneratedRegex(@"^0x(?<block>[0-9a-fA-F]+): branch on !?vw_any\(")]
    private static partial Regex AnyBranchPattern();

    /// <summary>The exchanges of one translation: first-lane sites, thread ids read directly, any-lane sites.</summary>
    private sealed record ExchangeSites(Dictionary<long, int> FirstLane, Dictionary<long, string> Direct, Dictionary<long, int> AnyLane)
    {
        /// <summary>The skips every thread enters instead of exchanging them (Waves.EnteredSkips).</summary>
        public IReadOnlySet<long> Entered { get; init; } = new HashSet<long>();
    }

    /// <summary>
    /// The wave form a program keeps: a program that cannot tell emulated wave operations from native ones gets the
    /// native ones (Waves.NativeWaveCheck); a wave64 compute program its lanes and windows (<see cref="ComputeWaves"/>).
    /// </summary>
    private static void WaveForm(TranslationState state)
    {
        if (state.EmulateWaves && NativeWaveCheck.Reason(state) is null)
        {
            state.EmulateWaves = false;
            state.NativeWaves = true;
        }

        ComputeWaves(state);
    }

    /// <summary>
    /// A wave64 compute program whose group holds more than 32 threads: whether 32-lane hardware waves give console
    /// results (the window analysis in its compute form), and lane numbers from the group index where it reads them.
    /// One that reads other lanes by number is pinned to 64 lanes (HlslTranslator.PinWaveSize), where the hardware's
    /// lane numbers are the console's, and keeps them; a group of at most 32 threads is pinned to 32 lanes.
    /// </summary>
    private static void ComputeWaves(TranslationState state)
    {
        if (state.Stage != ShaderStage.Compute || !state.IsWave64 || state.GroupThreads <= Wave32)
        {
            return;
        }

        var lines = state.Prologue.Concat(state.Blocks.SelectMany(block => block.Lines)).Concat(state.Blocks.Select(block => block.Exit.Condition).OfType<string>()).ToList();
        state.ComputeLanes = RowsInWave(state) && lines.Any(line => LaneCallPattern().IsMatch(line)) && !lines.Any(line => LaneIndexedPattern().IsMatch(line));
        state.ComputeWindows = new WindowAnalysis(state.Blocks, state.Prologue, state.GroupThreads) { Compute = true }.Check();
        state.HalfLanes = state.PinsWaves && HalfLanes.Apply(state.ComputeWindows, state.LaneReach, state.GroupThreads, lines.Any(line => LaneIndexedPattern().IsMatch(line)));

        if (state.HalfLanes)
        {
            state.ComputeLanes = true;
        }
    }

    /// <summary>
    /// Whether every hardware wave holds threads of one console wave: a 1D group, or rows of at most 32 threads (a power of
    /// two). NVIDIA numbers a 2D group's threads in 2x2 quads (an 8x8 group's hardware lanes 0, 1, 4, 5 are group
    /// indices 0..3), so a 32-lane wave spans two rows and, with rows of 64 threads, two console waves.
    /// </summary>
    private static bool RowsInWave(TranslationState state)
    {
        var threads = state.Config.Compute?.NumThreads;

        if (threads is null || threads.Value.Y * threads.Value.Z == 1)
        {
            return true;
        }

        return threads.Value.X <= Wave32 && System.Numerics.BitOperations.IsPow2(threads.Value.X);
    }

    [GeneratedRegex(@"\b(?:vw_lane|lane_bit|vw_ballot)\(")]
    private static partial Regex LaneCallPattern();

    // The reads of other lanes by number WaveUsageAnalyzer calls lane-indexed.
    [GeneratedRegex(@"\b(?:vw_read\w*|WaveReadLaneAt|WaveActive(?:Sum|Product|Min|Max|BitAnd|BitOr|BitXor|AllEqual)|WavePrefix\w+|WaveMultiPrefix\w+|WaveMatch)\s*\(")]
    private static partial Regex LaneIndexedPattern();

    private static void Run(TranslationState state)
    {
        var operands = new OperandAccess(state, new ImplicitInputs(state));
        var translator = new InstructionTranslator(state, operands, InstructionEmitters.Create(state, operands));
        new ControlFlowTranslator(state, operands, translator).Run();
    }
}
