// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.D3D12X.Pipelines;
using FiveStar.Shaders.Compilation;
using FiveStar.Shaders.Translation.Core;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>A make request carries the loader's translator choices to the compile host, every one of them.</summary>
public sealed class TranslationWireTests
{
    [Fact]
    public void The_compile_host_reads_the_choices_the_loader_wrote()
    {
        var sent = CorpusOptions.DefaultTranslation with
        {
            Loops = LoopCaps.Victory,
            RoundsPerStop = 300,
            SuperstepCarry = false,
            FastWaves = true,
            AnyLaneExchange = false,
            TypedImageViews = true,
            SharedExponentSamples = true,
            MeshPayload = true,
            PairedLanes = true,
            SharedExponentPrograms = ["TiledLighting", "Probe"],
        };

        using var stream = new MemoryStream();

        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            TranslationWire.Write(writer, sent);
        }

        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        var read = TranslationWire.Read(reader);

        Assert.Equal(sent with { SharedExponentPrograms = Array.Empty<string>() }, read with { SharedExponentPrograms = Array.Empty<string>() });
        Assert.Equal(sent.SharedExponentPrograms, read.SharedExponentPrograms);
        Assert.Equal(stream.Length, stream.Position);
    }

    [Fact]
    public void The_wire_knows_every_choice_the_translator_has()
    {
        // A new translator choice must be written to the compile host too (TranslationWire), or its programs lose it.
        string[] known = ["StructuredControlFlow", "PinWaveSize", "EmulateWaveSize", "Loops", "RoundsPerStop", "SuperstepCarry", "FastWaves", "AnyLaneExchange", "TypedImageViews", "SharedExponentSamples", "MeshPayload", "PairedLanes", "SharedExponentPrograms"];

        Assert.Equal(known.Order(StringComparer.Ordinal), typeof(FiveStar.Shaders.Translation.TranslationOptions).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Defaults_stay_defaults()
    {
        using var stream = new MemoryStream();

        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            TranslationWire.Write(writer, CorpusOptions.DefaultTranslation);
        }

        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        var read = TranslationWire.Read(reader);

        Assert.Null(read.Loops);
        Assert.Null(read.RoundsPerStop);
        Assert.Equal(CorpusOptions.DefaultTranslation with { SharedExponentPrograms = Array.Empty<string>() }, read with { SharedExponentPrograms = Array.Empty<string>() });
        Assert.Empty(read.SharedExponentPrograms);
    }
}
