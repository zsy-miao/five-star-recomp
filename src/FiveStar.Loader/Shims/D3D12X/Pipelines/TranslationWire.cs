// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Translation;
using FiveStar.Shaders.Translation.Core;

namespace FiveStar.Loader.Shims.D3D12X.Pipelines;

/// <summary>
/// The translator choices a make request carries to the compile host (<see cref="CompileHostProtocol"/>), field by field:
/// the host translates as the loader does, not with the defaults (typed image views, loop caps, shared-exponent programs,
/// the mesh launch payload and the paired form were left out of the programs it made).
/// </summary>
internal static class TranslationWire
{
    public static void Write(BinaryWriter writer, TranslationOptions options)
    {
        writer.Write(options.StructuredControlFlow);
        writer.Write(options.PinWaveSize);
        writer.Write(options.EmulateWaveSize);

        writer.Write(options.Loops is not null);
        var loops = options.Loops ?? LoopCaps.Default;
        writer.Write(loops.Compute);
        writer.Write(loops.Geometry);
        writer.Write(loops.Pixel);
        writer.Write(loops.StepsPerIteration);

        writer.Write(options.RoundsPerStop is not null);
        writer.Write(options.RoundsPerStop ?? 0);

        writer.Write(options.SuperstepCarry);
        writer.Write(options.FastWaves);
        writer.Write(options.AnyLaneExchange);
        writer.Write(options.TypedImageViews);

        writer.Write(options.SharedExponentSamples);
        writer.Write(options.MeshPayload);
        writer.Write(options.PairedLanes);

        writer.Write(options.SharedExponentPrograms.Count);

        foreach (var name in options.SharedExponentPrograms)
        {
            writer.Write(name);
        }
    }

    public static TranslationOptions Read(BinaryReader reader)
    {
        var structured = reader.ReadBoolean();
        var pin = reader.ReadBoolean();
        var emulate = reader.ReadBoolean();

        var hasLoops = reader.ReadBoolean();
        var loops = new LoopCaps(reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64());

        var hasRounds = reader.ReadBoolean();
        var rounds = reader.ReadInt32();

        var options = new TranslationOptions(structured, pin, emulate)
        {
            SuperstepCarry = reader.ReadBoolean(),
            FastWaves = reader.ReadBoolean(),
            AnyLaneExchange = reader.ReadBoolean(),
            TypedImageViews = reader.ReadBoolean(),
            SharedExponentSamples = reader.ReadBoolean(),
            MeshPayload = reader.ReadBoolean(),
            PairedLanes = reader.ReadBoolean(),
        };

        var count = reader.ReadInt32();
        var programs = new List<string>(count);

        for (var index = 0; index < count; index++)
        {
            programs.Add(reader.ReadString());
        }

        options = options with { SharedExponentPrograms = programs };

        if (hasLoops)
        {
            options = options with { Loops = loops };
        }

        if (hasRounds)
        {
            options = options with { RoundsPerStop = rounds };
        }

        return options;
    }
}
