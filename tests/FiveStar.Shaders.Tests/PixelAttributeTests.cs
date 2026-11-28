// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using FiveStar.Shaders.Containers;
using FiveStar.Shaders.Disassembly;
using FiveStar.Shaders.Hardware;
using FiveStar.Shaders.Translation;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// A pixel program's attrN numbers only the inputs it reads; the interpolant table names each one's input register.
/// PS_ShadowRenderNoMisc does not read TEXCOORD0 and reads TEXCOORD1.xyz and TEXCOORD2.xyz as attr0 and attr1: taken
/// as the N-th input register, attr0 was TEXCOORD0 (two components, z read as 0) and attr1 TEXCOORD1.
/// </summary>
public sealed class PixelAttributeTests
{
    private const int BlockBytes = 0x300;
    private const int TableField = 0x138;
    private const int InputEnableField = 0x248;
    private const uint PerspectiveCenterAndPosition = 0xF02;

    [Fact]
    public void An_attribute_reads_the_input_register_the_interpolant_table_names()
    {
        // attr0 -> register 2 (TEXCOORD1), attr1 -> register 3 (TEXCOORD2); entry word a: index << 24 | mask << 16 | register << 8 | 6.
        var hlsl = Translate([0x00070206, 0x01070306]);

        Assert.Contains("unused0_xy : TEXCOORD0;", hlsl, StringComparison.Ordinal);
        Assert.Contains("a1_xyz : TEXCOORD1;", hlsl, StringComparison.Ordinal);
        Assert.Contains("a2_xyz : TEXCOORD2;", hlsl, StringComparison.Ordinal);
        Assert.Contains("asuint(attr1.z)", hlsl, StringComparison.Ordinal);
        Assert.Contains("asuint(attr2.x)", hlsl, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_table_attrN_is_the_nth_input_register()
    {
        var hlsl = Translate([]);

        Assert.Contains("a0_xy : TEXCOORD0;", hlsl, StringComparison.Ordinal);
        Assert.Contains("asuint(attr0.z)", hlsl, StringComparison.Ordinal);
    }

    private static string Translate(uint[] table)
    {
        string[] text =
        [
            "s_mov_b32 m0, s2",
            "v_interp_p1_f32_e32 v3, v0, attr0.z",
            "v_interp_p2_f32_e32 v3, v1, attr0.z",
            "v_interp_p1_f32_e32 v4, v0, attr1.x",
            "v_interp_p2_f32_e32 v4, v1, attr1.x",
            "exp mrt0 v3, v4, v3, v4 done vm",
            "s_endpgm",
        ];
        var instructions = text.Select((line, index) => new Instruction(index * 8, 8, line)).ToList();
        var block = new byte[BlockBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(InputEnableField), PerspectiveCenterAndPosition);

        for (var entry = 0; entry < table.Length; entry++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(TableField + (8 * entry)), table[entry]);
        }

        SignatureElement[] inputs =
        [
            new("SV_Position", 0, "SV_Position", "float", 0, "xyzw", 3, 0),
            new("TEXCOORD", 0, string.Empty, "float", 1, "xy", 0, 0),
            new("TEXCOORD", 1, string.Empty, "float", 2, "xyz", 7, 0),
            new("TEXCOORD", 2, string.Empty, "float", 3, "xyz", 7, 0),
        ];
        var config = new ShaderConfig { Stage = HardwareStage.Pixel, WaveSize = 32, Pixel = PixelBlock.Decode(block, 16) };
        var program = new ShaderProgram(ShaderStage.Pixel, instructions, new byte[instructions.Count * 8], new ShaderSignatures(inputs, []), config, null);

        return HlslTranslator.Translate(program, new TranslationOptions(StructuredControlFlow: true, PinWaveSize: false, EmulateWaveSize: true)).Hlsl;
    }
}
