// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Containers;
using FiveStar.Shaders.Disassembly;
using FiveStar.Shaders.Hardware;
using FiveStar.Shaders.Translation;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// A vertex or mesh program's paramN is the output register its parameter table names, not the N-th one. A register
/// packed into another parameter's f16 halves has no parameter, and a clip distance can be exported as param0 too:
/// MS_VS_TransformLit a21df8c7 wrote its previous-frame position (param14) nowhere and param13 (xy) as TEXCOORD14,
/// which PS_TexturedDeferred reads as that position, so its velocity divided by a w of 0 (issue #64's orange tiles).
/// </summary>
public sealed class ParamTableTests
{
    private const int HeaderBytes = 0x300;
    private const int TableStart = 0x1DC;
    private const int ExportCount = 0x29C;

    [Fact]
    public void The_table_is_read_in_export_order()
    {
        var registers = FssmHeader.Decode(Header([(7, 1), (6, 2), (6, 4)])).ParamRegisters;
        int[] expected = [1, 2, 4];

        Assert.Equal(expected, registers);
    }

    [Fact]
    public void A_parameter_writes_the_register_its_table_entry_names()
    {
        // param0 is the clip distance (register 1), param1 holds TEXCOORD0 with TEXCOORD1 in its high halves, param2 is TEXCOORD2.
        var hlsl = Translate([1, 2, 4]);

        Assert.Contains("float4 p0_xyzw : TEXCOORD0;", hlsl, StringComparison.Ordinal);
        Assert.Contains("float4 p2_xyzw : TEXCOORD2;", hlsl, StringComparison.Ordinal);
        Assert.Contains("o.p0_xyzw = x.param1.xyzw;", hlsl, StringComparison.Ordinal);
        Assert.Contains("o.p2_xyzw = x.param2.xyzw;", hlsl, StringComparison.Ordinal);
        Assert.DoesNotContain("x.param0.xyzw;", hlsl, StringComparison.Ordinal);
        Assert.Contains("param2lo : ATTRLO2;", hlsl, StringComparison.Ordinal);
    }

    /// <summary>
    /// Two params each holding a second register in their high halves (registers 3 and 5 have no param): the later
    /// params and their f16 copies carry the position of the register they write, as the pixel shader numbers its
    /// inputs and ATTRLO/ATTRHI halves. In the console's 11,400 VS/MS + PS pairs every f16-read input sits at the same
    /// position in both signatures.
    /// </summary>
    [Fact]
    public void Params_after_several_packed_registers_keep_their_register_positions()
    {
        var hlsl = Translate([2, 4, 6], Registers(6));

        Assert.Contains("o.p0_xyzw = x.param0.xyzw;", hlsl, StringComparison.Ordinal);
        Assert.Contains("float4 p2_xyzw : TEXCOORD2;", hlsl, StringComparison.Ordinal);
        Assert.Contains("o.p2_xyzw = x.param1.xyzw;", hlsl, StringComparison.Ordinal);
        Assert.Contains("float4 p4_xyzw : TEXCOORD4;", hlsl, StringComparison.Ordinal);
        Assert.Contains("o.p4_xyzw = x.param2.xyzw;", hlsl, StringComparison.Ordinal);

        Assert.Contains("param1lo : ATTRLO2;", hlsl, StringComparison.Ordinal);
        Assert.Contains("param2hi : ATTRHI4;", hlsl, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_table_paramN_is_the_nth_register()
    {
        var hlsl = Translate(null);

        Assert.Contains("o.p0_xyzw = x.param0.xyzw;", hlsl, StringComparison.Ordinal);
        Assert.Contains("o.p1_xyzw = x.param1.xyzw;", hlsl, StringComparison.Ordinal);
        Assert.Contains("o.p2_xyzw = x.param2.xyzw;", hlsl, StringComparison.Ordinal);
    }

    private static byte[] Header((byte Type, byte Register)[] entries)
    {
        var header = new byte[HeaderBytes];
        "FSSM"u8.CopyTo(header);
        header[0x100] = (byte)HardwareStage.Vertex;

        for (var slot = 0; slot < entries.Length; slot++)
        {
            var at = TableStart + (6 * slot);
            header[at] = entries[slot].Type;
            header[at + 1] = entries[slot].Register;
            header[at + 2] = (byte)slot;
        }

        header[ExportCount] = (byte)entries.Length;

        return header;
    }

    /// <summary>SV_Position (register 0), a clip distance (1), then TEXCOORD0.. in registers 2 to <paramref name="last"/>.</summary>
    private static SignatureElement[] Registers(int last)
    {
        SignatureElement[] system =
        [
            new("SV_Position", 0, "SV_Position", "float", 0, "xyzw", 0xF, 0),
            new("SV_ClipDistance", 0, "SV_ClipDistance", "float", 1, "xyzw", 0xF, 0),
        ];

        return [.. system, .. Enumerable.Range(2, last - 1).Select(register => new SignatureElement("TEXCOORD", register - 2, string.Empty, "float", register, "xyzw", 0xF, 0))];
    }

    private static string Translate(int[]? table)
    {
        return Translate(table, Registers(4));
    }

    private static string Translate(int[]? table, SignatureElement[] outputs)
    {
        string[] text =
        [
            "v_mov_b32_e32 v1, 1.0",
            "exp pos0 v1, v1, v1, v1 done",
            "exp param0 v1, v1, v1, v1",
            "exp param1 v1, v1, v1, v1",
            "exp param2 v1, v1, v1, v1",
            "s_endpgm",
        ];
        var instructions = text.Select((line, index) => new Instruction(index * 8, 8, line)).ToList();
        var vertex = new VertexConfig { VgprComponentCount = 0, ParamExports = 3, FetchShader = false, FetchInputs = [] };
        var config = new ShaderConfig { Stage = HardwareStage.Vertex, WaveSize = 64, UserSgprs = 0, Vertex = vertex, ParamRegisters = table };
        var program = new ShaderProgram(ShaderStage.Vertex, instructions, new byte[instructions.Count * 8], new ShaderSignatures([], outputs), config, null);

        return HlslTranslator.Translate(program, new TranslationOptions(StructuredControlFlow: true, PinWaveSize: false, EmulateWaveSize: true)).Hlsl;
    }
}
