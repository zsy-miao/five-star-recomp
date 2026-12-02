// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Shims.D3D12X.Pipelines;
using FiveStar.Loader.Tests.Support;
using FiveStar.Shaders.Compilation;
using FiveStar.Shaders.Translation;
using FiveStar.Shaders.Translation.Core;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// The compile host translates a program as the loader does: under translator choices other than the defaults (typed
/// image views, loop caps, the mesh launch payload) a make request read back by the host gives the HLSL the loader's
/// own producer gives, and that HLSL is not the defaults' (the host used to translate with the defaults).
/// </summary>
public sealed class HostTranslationTests
{
    private const int ProgramsLooked = 400;
    private const int ProgramsCompared = 6;

    private static readonly TranslationOptions Chosen = CorpusOptions.DefaultTranslation with
    {
        TypedImageViews = true,
        Loops = LoopCaps.Victory,
        MeshPayload = true,
    };

    [OnDemandFact]
    public void A_program_made_in_the_host_translates_as_the_loaders_own()
    {
        var work = Directory.CreateTempSubdirectory("fivestar-host-translation-");

        try
        {
            var source = PipelineFactAttribute.ShaderFolder!;
            var adapter = new FiveStar.Graphics.AdapterInfo(0, "test", false, "6.8", 32, 32, "Tier1");
            var warnings = new OnceLog(new LoaderLog(TextWriter.Null, null, false));
            var backend = new InProcessBackend(null, null);

            // The request carries the loader's header and choices, as ProgramProducer.MakeInHost sends them.
            var loader = InProcess(source, work.FullName, adapter, backend, warnings, Chosen);
            var defaults = InProcess(source, work.FullName, adapter, backend, warnings, CorpusOptions.DefaultTranslation);
            var request = ReadBack(new MakeRequest(string.Empty, source, work.FullName, adapter, loader.Header, Chosen));
            var host = CompileHostServer.Producer(request, backend, warnings);
            var compared = 0;

            foreach (var path in Directory.EnumerateFiles(source, "*.fssm").Order(StringComparer.Ordinal).Take(ProgramsLooked))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                var chosen = loader.Prepare(name).Request?.Hlsl;
                var plain = defaults.Prepare(name).Request?.Hlsl;

                if (chosen is null || chosen == plain)
                {
                    continue;
                }

                Assert.Equal(chosen, host.Prepare(name).Request?.Hlsl);
                compared++;

                if (compared == ProgramsCompared)
                {
                    break;
                }
            }

            Assert.True(compared > 0, "no program among the first ones translates differently under the chosen options");
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    /// <summary>A producer as the loader makes its own, with <paramref name="translation"/> given to it directly.</summary>
    private static ProgramProducer InProcess(string programs, string folder, FiveStar.Graphics.AdapterInfo adapter, InProcessBackend backend, OnceLog warnings, TranslationOptions translation)
    {
        var picker = new ProgramVariantPicker(new FiveStar.Graphics.Programs.ShaderManifest([]), adapter, warnings);
        var compiler = new DxilBackendCompiler(DxcOptions.Defaults(string.Empty, retry: false), null, backend);

        return new ProgramProducer(programs, folder, picker, compiler, SlowCompiles.Read([], compiler.Options.CompileTimeout)) { Translation = translation };
    }

    /// <summary>The request as the host reads it from the loader's message.</summary>
    private static MakeRequest ReadBack(MakeRequest request)
    {
        using var stream = new MemoryStream();

        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            CompileHostProtocol.WriteMake(writer, 1, ThreadPriority.Normal, request);
        }

        stream.Position = 0;
        using var reader = new BinaryReader(stream);

        return CompileHostProtocol.ReadRequest(reader).Make!;
    }
}
