// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;
using FiveStar.Shaders.Analysis;
using FiveStar.Shaders.Translation.Stages;

namespace FiveStar.Shaders.Translation;

/// <summary>
/// Translates a native RDNA program into HLSL (shader model 6.7). One HLSL invocation is one GPU lane: registers are
/// uint variables, EXEC is a per-lane bool, control flow is a wave-uniform dispatch over basic blocks (or, as an option,
/// structured if/else and loops) and resources are bindless heap indices. docs/shader-translation.md describes the model.
/// </summary>
public static partial class HlslTranslator
{
    private const int Wave32 = 32;
    private const int Wave64 = 64;

    /// <summary>The narrowest hardware wave: a group of more threads runs as several.</summary>
    private const int HardwareWave32 = 32;
    private const int DefaultComputeThreads = 64;
    private const int GroupAxes = 3;

    /// <summary>A wave64 compute program that runs in 32-lane halves (Waves.HalfLanes): pinned to 32 lanes.</summary>
    internal const string HalfLanesDefine = "#define VW_HALF_LANES 1";

    /// <summary>The program's own groupshared memory (the prelude's exchange buffers are in rdna_prelude.hlsli).</summary>
    private const string GroupsharedLds = "groupshared uint g_lds[";

    /// <summary>
    /// Translates a program in the dispatch form without wave-size pins, with wave-size emulation; throws
    /// <see cref="UnsupportedProgramException"/> for what it cannot handle.
    /// </summary>
    public static TranslationResult Translate(ShaderProgram program)
    {
        return Translate(program, new TranslationOptions(StructuredControlFlow: false, PinWaveSize: false, EmulateWaveSize: true));
    }

    /// <summary>Translates a program; throws <see cref="UnsupportedProgramException"/> for what it cannot handle.</summary>
    public static TranslationResult Translate(ShaderProgram program, TranslationOptions options)
    {
        string hlsl;

        if (program.Stage == ShaderStage.Geometry)
        {
            hlsl = GeometryProgramBuilder.Build(program, options);
        }
        else
        {
            hlsl = ProgramTranslator.Translate(program, program.Instructions, program.Stage, copyShader: false, options);
        }

        if (options.PinWaveSize && program.Stage == ShaderStage.Compute)
        {
            hlsl = PinWaveSize(hlsl, program.Config.WaveSize, GroupThreads(program));
        }

        return new TranslationResult(program.Stage, hlsl);
    }

    /// <summary>
    /// The variant of a translated wave64 compute program (typically one pinned to <c>[WaveSize(64)]</c>, which it drops)
    /// for GPUs without 64-lane waves: when its thread
    /// group fits in one console wave, the group runs as that wave and the wave operations exchange through groupshared
    /// memory (VW_GROUP_WAVE in rdna_prelude.hlsli). Throws <see cref="UnsupportedProgramException"/> with the reason when
    /// that is not possible: the group holds several console waves, which can branch apart, or a wave operation sits
    /// under a per-lane condition, where not every thread would reach its barrier.
    /// </summary>
    public static string GroupWaveVariant(string hlsl)
    {
        const string Pin = "[WaveSize(64)]\n";

        var threads = NumThreadsPattern().Match(hlsl);

        if (!threads.Success)
        {
            throw new UnsupportedProgramException("no numthreads");
        }

        var group = Enumerable.Range(1, GroupAxes).Aggregate(1, (product, index) => product * int.Parse(threads.Groups[index].Value, System.Globalization.CultureInfo.InvariantCulture));

        if (group > Wave64)
        {
            throw new UnsupportedProgramException($"group of {group} threads holds several waves");
        }

        var line = ConditionalWaveOperation(hlsl);

        if (line is not null)
        {
            throw new UnsupportedProgramException($"wave operation under a per-lane condition: {line}");
        }

        var defines = $"#define VW_GROUP_WAVE 1\n#define VW_WAVE {Wave64}\n#define VW_GROUP_SIZE {group}u\n";
        var body = hlsl.Replace(Pin, string.Empty, StringComparison.Ordinal);

        // More than one 32-lane hardware wave: LDS a lane reads may come from the other one (Waves.GroupLdsBarriers).
        if (group > HardwareWave32)
        {
            body = Waves.GroupLdsBarriers.Insert(body);
        }

        return defines + body;
    }

    /// <summary>
    /// The superstep form of a mesh or compute program for hardware waves narrower than its console wave: every wave
    /// operation is a step of the whole thread group through groupshared memory (rdna_superstep.hlsli), so the program
    /// gives console results on any hardware wave, also when its group holds several console waves that branch apart.
    /// Throws <see cref="UnsupportedProgramException"/> when a statement cannot be cut into steps.
    /// </summary>
    public static string SuperstepVariant(ShaderProgram program, TranslationOptions options)
    {
        if (program.Stage is not (ShaderStage.Mesh or ShaderStage.Compute))
        {
            throw new UnsupportedProgramException("superstep: not a mesh or compute program");
        }

        return ProgramTranslator.TranslateSupersteps(program, options);
    }

    /// <summary>
    /// The paired form of a wave64 mesh program for 32-lane hardware waves (<see cref="Waves.PairedLanes"/>: one thread
    /// runs console lanes n and n + 32), made from its emulated native form translated without exchanges and with every
    /// wave operation kept. Throws <see cref="UnsupportedProgramException"/> with the reason when the program is not
    /// eligible.
    /// </summary>
    public static string PairedVariant(ShaderProgram program, TranslationOptions options)
    {
        if (program.Stage != ShaderStage.Mesh)
        {
            throw new UnsupportedProgramException("paired: not a mesh program");
        }

        var kept = Waves.UniformWaveOperations.Disabled;
        Waves.UniformWaveOperations.Disabled = true;

        try
        {
            var native = Translate(program, options with { AnyLaneExchange = false, FastWaves = false, EmulateWaveSize = true }).Hlsl;
            var (paired, reason) = Waves.PairedLanes.Rewrite(native);

            return paired ?? throw new UnsupportedProgramException($"paired: {reason}");
        }
        finally
        {
            Waves.UniformWaveOperations.Disabled = kept;
        }
    }

    /// <summary>
    /// Adds [WaveSize(n)] (compute only in SM 6.7) when the program reads other lanes by lane number. A wave64 program
    /// whose group has at most 32 threads never has lanes 32..63, so it gets the wave32 pin every GPU offers. A wave32
    /// program with any wave operation gets it too: a wider hardware wave holds two console waves, whose masks hold 32
    /// lanes, so lanes 32..63 read their bit from the half the console does not have (a loop on such a mask never ends).
    /// A wave64 program whose group of 33 to 64 threads shares groupshared memory is pinned to 64 as well: the console
    /// runs the group as one wave, whose LDS stores and reads need no s_barrier, while unpinned 32-lane hardware runs two
    /// waves that race (CS_MaterialTiles zeroes, ORs and reads its tile mask so: the other wave's class bits were lost
    /// and the tiled lighting culled nearly every tile). Without 64-lane waves the pinned program runs as its group-wave
    /// variant, with the barriers <see cref="Waves.GroupLdsBarriers"/> adds. A wave64 program whose group holds several
    /// console waves is pinned to 64 when it shares groupshared memory and counts or ranks a wave's lanes
    /// (<see cref="WaveAggregatePattern"/>): such a program keeps each wave's count in LDS under a wave number it takes
    /// from the thread index (thread / 64), so on 32-lane hardware both halves of a console wave count from lane 0 and
    /// store to the same slot. cascadeshadows_classify~CS_WriteRasterClassificationResults so lost about half the tiles
    /// of its lists and left slots of an earlier frame (w457: 824 of 1,643 valid tiles in no list, 61 stale entries),
    /// and those tiles kept the clear's shadow: blocky bands of sunlight in the cell and the yard. Without 64-lane waves
    /// the pinned program runs as its superstep form. A wave64 program left unpinned reads its lane numbers from the
    /// group index (VW_COMPUTE_LANES), the console's on any hardware wave; one whose group of 33 to 64 threads 32-lane
    /// hardware waves would run otherwise says why in its header (the window analysis in its compute form) but is not
    /// pinned for it: the group-wave form broke the strand hair and the figure in the prologue (w950, w953, w955).
    /// </summary>
    internal static string PinWaveSize(string hlsl, int? waveSize, int groupThreads)
    {
        return Pin(hlsl, waveSize, groupThreads, countsWaves: true);
    }

    /// <summary>
    /// Whether <paramref name="hlsl"/> holds the wave64 pin only because it counts or ranks a wave's lanes into LDS
    /// (<see cref="PinWaveSize"/>): without a wave32 variant such a program stays unpinned, as before that rule, since a
    /// GPU without 64-lane waves refuses a pinned program and its work would be lost (vfx_triangleClip's
    /// CS_CollectTriangles has no superstep form).
    /// </summary>
    internal static bool PinnedForWaveCounts(string hlsl, ShaderProgram program)
    {
        const string Pin64 = "[WaveSize(64)]\n";

        if (program.Stage != ShaderStage.Compute || !hlsl.Contains(Pin64, StringComparison.Ordinal))
        {
            return false;
        }

        var unpinned = Unpin(hlsl);

        return Pin(unpinned, program.Config.WaveSize, GroupThreads(program), countsWaves: false) == unpinned;
    }

    /// <summary>The program without its wave64 pin.</summary>
    internal static string Unpin(string hlsl)
    {
        return hlsl.Replace("[WaveSize(64)]\n", string.Empty, StringComparison.Ordinal);
    }

    private static string Pin(string hlsl, int? waveSize, int groupThreads, bool countsWaves)
    {
        const string EntryAttribute = "[numthreads(";

        var entry = hlsl.IndexOf(EntryAttribute, StringComparison.Ordinal);

        if (waveSize is null || entry < 0)
        {
            return hlsl;
        }

        var pin = waveSize.Value;

        // Halves of a console wave are 32-lane hardware waves (Waves.HalfLanes): its threads are numbered for them.
        if (hlsl.Contains(HalfLanesDefine + "\n", StringComparison.Ordinal))
        {
            return hlsl.Insert(entry, $"[WaveSize({Wave32})]\n");
        }

        if (pin == Wave64 && groupThreads <= Wave32)
        {
            pin = Wave32;
        }

        var dependence = WaveUsageAnalyzer.Dependence(hlsl);
        bool lds = pin == Wave64 && hlsl.Contains(GroupsharedLds, StringComparison.Ordinal);
        bool oneWave = pin == Wave64 && groupThreads is > Wave32 and <= Wave64;
        bool sharesLds = lds && oneWave;
        bool aggregatesWaves = countsWaves && lds && groupThreads > Wave64 && WaveAggregatePattern().IsMatch(hlsl, entry);

        if (!sharesLds && !aggregatesWaves && dependence != WaveDependence.LaneIndexed && (dependence == WaveDependence.Agnostic || pin != Wave32))
        {
            return hlsl;
        }

        return hlsl.Insert(entry, $"[WaveSize({pin})]\n");
    }

    private static int GroupThreads(ShaderProgram program)
    {
        var threads = program.Config.Compute?.NumThreads;

        if (threads is null)
        {
            return DefaultComputeThreads;
        }

        return threads.Value.X * threads.Value.Y * threads.Value.Z;
    }

    /// <summary>The first line that calls a group-wave operation where only some threads may get to it, else null.</summary>
    private static string? ConditionalWaveOperation(string hlsl)
    {
        foreach (var line in hlsl.Split('\n'))
        {
            foreach (Match call in GroupWaveCallPattern().Matches(line))
            {
                if (PerLaneConditionPattern().Matches(line).Any(condition => condition.Index < call.Index))
                {
                    return line.Trim();
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"\[numthreads\((\d+), (\d+), (\d+)\)\]")]
    private static partial Regex NumThreadsPattern();

    /// <summary>A count of a wave's lanes (s_bcnt1 of a lane mask) or a lane's rank in a mask (v_mbcnt).</summary>
    [GeneratedRegex(@"\bvw_count\(|\bvw_lane\(\) < 32 \?")]
    private static partial Regex WaveAggregatePattern();

    [GeneratedRegex(@"\b(vw_read|vw_ballot|vw_any|vw_count|readfirstlane)\(")]
    private static partial Regex GroupWaveCallPattern();

    // Before the call: a short-circuit operator (HLSL 2021) or an if on a lane value (wave-uniform conditions are scc or
    // the wave operations themselves).
    [GeneratedRegex(@"&&|\|\||\?|\bif \((?!scc\b|!scc\b|vw_any\(|!vw_any\()")]
    private static partial Regex PerLaneConditionPattern();
}
