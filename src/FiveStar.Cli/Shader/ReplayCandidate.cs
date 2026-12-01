// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using FiveStar.Graphics.Replay;
using FiveStar.Shaders.Compilation;
using FiveStar.Shaders.Disassembly;
using FiveStar.Shaders.Translation;

namespace FiveStar.Cli.Shader;

/// <summary>
/// The program a replay runs: the captured DXIL, a hand-edited HLSL file, or the captured console program translated
/// by this build (the default translation options of <c>fivestar shader translate</c>, the loader's defines before it),
/// compiled in <c>replay-work</c> of the capture folder; null compile time for the captured DXIL.
/// </summary>
internal sealed record ReplayCandidate(string Source, byte[] Dxil, double? CompileMilliseconds)
{
    private const string WorkFolder = "replay-work";
    private const string MeshProfile = "ms";
    private const string ComputeProfile = "cs";

    /// <summary>The wave size a wave64-pinned translation asks for.</summary>
    private const int PinnedLanes = 64;
    private static readonly TimeSpan CompileTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The captured DXIL, as the pipeline was built from it; for a mesh draw the captured HLSL in its replay form.</summary>
    public static ReplayCandidate Captured(CaptureFolder folder, DispatchCapture capture, IShaderCompiler compiler)
    {
        if (IsMesh(capture) && capture.Program.Hlsl is not null)
        {
            return Compile(compiler, Work(folder, capture, useCaptured: true), capture, File.ReadAllText(folder.PathOf(capture.Program.Hlsl)), "captured HLSL");
        }

        if (capture.Program.Dxil is null)
        {
            throw new ArgumentException("the capture holds no DXIL; replay it with --hlsl or --translator current");
        }

        return new ReplayCandidate("captured DXIL", folder.ReadFile(capture.Program.Dxil), null);
    }

    /// <summary>An HLSL file compiled as it is, with the capture's runtime headers beside it when it kept them.</summary>
    public static ReplayCandidate FromHlsl(CaptureFolder folder, DispatchCapture capture, string path, IShaderCompiler compiler)
    {
        var work = Work(folder, capture, useCaptured: true);

        return Compile(compiler, work, capture, File.ReadAllText(path), $"HLSL {path}");
    }

    /// <summary>
    /// The captured FSSM translated by this build, with the defines the loader put before the program; with
    /// <paramref name="groupWave"/>, or on a device whose waves have fewer than 64 lanes
    /// (<paramref name="waveLaneCountMax"/>), the wave32 variant of a wave64-pinned program, as the loader runs it there;
    /// with <paramref name="superstep"/> a mesh program's superstep form, as the loader runs it where the native form
    /// needs wider waves; with <paramref name="paired"/> its paired form (the loader's <c>--paired-lanes</c>).
    /// </summary>
    public static ReplayCandidate FromTranslator(CaptureFolder folder, DispatchCapture capture, IShaderCompiler compiler, bool groupWave = false, int waveLaneCountMax = PinnedLanes, bool superstep = false, bool paired = false)
    {
        if (capture.Program.Fssm is null)
        {
            throw new ArgumentException("the capture holds no console program (FSSM) to translate");
        }

        var loader = new ProgramLoader(new RdnaDecoder());
        var program = CorpusTranslator.TranslateFile(loader, folder.PathOf(capture.Program.Fssm), null, CorpusOptions.DefaultTranslation);

        if (program.Hlsl is null)
        {
            throw new InvalidOperationException($"the translator refused {capture.Program.Name}: {program.Status} {program.Reason}");
        }

        var body = program.Hlsl;
        var source = "current translator";

        if (superstep)
        {
            var loaded = loader.Load(folder.PathOf(capture.Program.Fssm), null).Program ?? throw new InvalidOperationException($"{capture.Program.Name} did not load");
            body = HlslTranslator.SuperstepVariant(loaded, CorpusOptions.DefaultTranslation.ForProgram(capture.Program.Name));
            source += ", superstep form";
        }

        if (paired)
        {
            var translation = CorpusOptions.DefaultTranslation with { PairedLanes = true };
            var variant = CorpusTranslator.TranslateFile(loader, folder.PathOf(capture.Program.Fssm), null, translation).GroupWave?.Hlsl;

            if (variant is null || !variant.StartsWith(TranslationOptions.PairedLanesComment, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{capture.Program.Name} has no paired form (not eligible, or its native form runs on any wave)");
            }

            body = variant;
            source += ", paired form";
        }
        else if (groupWave)
        {
            body = program.GroupWave?.Hlsl ?? throw new InvalidOperationException($"{capture.Program.Name} has no wave32 variant: {program.GroupWave?.Reason ?? "not wave64-pinned"}");
            source += ", wave32 variant";
        }
        else if (!superstep && !paired && UsesWave32Variant(program.GroupWave?.Hlsl is not null, waveLaneCountMax))
        {
            body = program.GroupWave!.Hlsl!;
            source += $", wave32 variant (the device's waves have at most {waveLaneCountMax} lanes)";
        }

        var work = Work(folder, capture, useCaptured: false);
        var hlsl = (capture.Program.Header ?? string.Empty) + body;

        return Compile(compiler, work, capture, hlsl, source);
    }

    /// <summary>
    /// Whether a translation runs as its wave32 variant without being asked: the program is pinned to 64-lane waves (it
    /// has such a variant) and the device has none, as the loader decides. The pinned form would not load there.
    /// </summary>
    public static bool UsesWave32Variant(bool hasVariant, int waveLaneCountMax)
    {
        return hasVariant && waveLaneCountMax < PinnedLanes;
    }

    /// <summary>Whether the capture is of a mesh draw: its program runs in its replay's compute form (MeshComputeFallback.ReplayRewrite).</summary>
    public static bool IsMesh(DispatchCapture capture)
    {
        return capture.Program.Profile == MeshProfile;
    }

    private static ReplayCandidate Compile(IShaderCompiler compiler, string work, DispatchCapture capture, string hlsl, string source)
    {
        var profile = capture.Program.Profile;

        if (IsMesh(capture))
        {
            var groups = capture.Dispatches.Count == 0 ? new CapturedDispatch(1, 1, 1) : capture.Dispatches[0];
            hlsl = MeshComputeFallback.ReplayRewrite(hlsl, groups.X, groups.Y, capture.FallbackTable);
            profile = ComputeProfile;
            source += ", compute form";
        }

        var path = Path.Combine(work, "candidate.hlsl");
        File.WriteAllText(path, hlsl);
        var clock = Stopwatch.StartNew();
        var outcome = compiler.Compile(new CompileRequest(path, hlsl, profile, DisableOptimizations: false), CompileTimeout);
        clock.Stop();

        if (!outcome.Succeeded)
        {
            throw new InvalidOperationException($"{source} did not compile: {DxcCompiler.FirstError(outcome.Error)}");
        }

        return new ReplayCandidate(source, File.ReadAllBytes(Path.ChangeExtension(path, ".dxil")), clock.Elapsed.TotalMilliseconds);
    }

    /// <summary>The work folder with the runtime headers: the capture's own when <paramref name="useCaptured"/> and kept, else this build's.</summary>
    private static string Work(CaptureFolder folder, DispatchCapture capture, bool useCaptured)
    {
        var work = folder.PathOf(WorkFolder);
        RuntimeIncludes.WriteTo(work);

        if (!useCaptured || capture.Program.Includes is null)
        {
            return work;
        }

        foreach (var name in RuntimeIncludes.Names)
        {
            var kept = Path.Combine(folder.PathOf(capture.Program.Includes), name);

            if (File.Exists(kept))
            {
                File.Copy(kept, Path.Combine(work, name), overwrite: true);
            }
        }

        return work;
    }
}
