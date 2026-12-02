// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Containers;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Tests.Warp;
using FiveStar.Shaders.Translation;
using SharpGen.Runtime;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>A producer linked to its pixel shader's interpolation modes creates a pipeline and shades as the pair should.</summary>
public sealed class StageLinkerTests
{
    // A vertex shader as the translator writes it: one parameter register holding two float2 elements, the second
    // different per vertex. Without modes dxc packs both into one register.
    private const string Producer = """
        struct Out {
          float2 p0_xy : TEXCOORD0;
          float2 p0_zw : TEXCOORD1;
          float4 pos0 : SV_Position;
        };
        Out main(uint vid : SV_VertexID) {
          Out o;
          float2 uv = float2((vid << 1) & 2, vid & 2);
          o.p0_xy = float2(1.5, 2.5);
          o.p0_zw = float2(vid * 10 + 1, vid * 10 + 2);
          o.pos0 = float4(uv * float2(1, -1) + float2(-1, 1), 0, 1);
          return o;
        }
        """;

    // The pixel shader reads the second element flat, so its own packing gives it a register of its own.
    private const string Consumer = """
        struct PSIn {
          float2 a0_xy : TEXCOORD0;
          nointerpolation float2 a0_zw : TEXCOORD1;
        };
        uint4 main(PSIn pin) : SV_Target0 {
          return uint4(asuint(pin.a0_xy), asuint(pin.a0_zw));
        }
        """;

    private const int Size = 8;

    // Linear (1.5, 2.5) and the flat value of vertex 0.
    private static readonly float[] Expected = [1.5f, 2.5f, 1f, 2f];

    [WarpFact]
    public void Linked_producer_creates_the_pipeline_and_passes_the_flat_value_of_the_provoking_vertex()
    {
        var folder = Directory.CreateTempSubdirectory("fivestar-link").FullName;
        var workbench = new ShaderWorkbench(ShaderToolchain.Find(), folder);
        var pixel = workbench.Compile("ps", Consumer, "ps");
        var inputs = PsvSignatureParser.Parse(DxbcContainer.Parse(pixel).Find(PsvSignatureParser.ChunkCode)!.Data.Span).Inputs;
        using var device = new WarpDevice();
        var runner = new WarpRunner(device, UserDataBinding.RootConstants);

        var unlinked = workbench.Compile("vs", Producer, "vs");
        Assert.ThrowsAny<SharpGenException>(() => runner.Graphics(Job(unlinked, pixel)));

        var linked = workbench.Compile("vs_linked", StageLinker.Link(Producer, inputs), "vs");
        var result = runner.Graphics(Job(linked, pixel));

        Assert.Equal(Expected, result.Pixel(0, Size / 2, Size / 2).Select(BitConverter.UInt32BitsToSingle));
    }

    // Two parameters of which the pixel shader reads .xy only: narrowed, they share one register on both sides.
    private const string WideProducer = """
        struct Out {
          float4 p0_xyzw : TEXCOORD0;
          float4 p1_xyzw : TEXCOORD1;
          float4 pos0 : SV_Position;
        };
        Out main(uint vid : SV_VertexID) {
          Out o;
          float2 uv = float2((vid << 1) & 2, vid & 2);
          o.p0_xyzw = float4(1.5, 2.5, 7, 8);
          o.p1_xyzw = float4(3.5, 4.5, 9, 10);
          o.pos0 = float4(uv * float2(1, -1) + float2(-1, 1), 0, 1);
          return o;
        }
        """;

    private const string NarrowConsumer = """
        struct PSIn {
          float4 a0_xyzw : TEXCOORD0;
          float4 a1_xyzw : TEXCOORD1;
        };
        uint4 main(PSIn pin) : SV_Target0 {
          float4 attr0 = 0;
          attr0.xyzw = pin.a0_xyzw;
          float4 attr1 = pin.a1_xyzw;
          return uint4(asuint(attr0.x), asuint(attr0.y), asuint(attr1.x), asuint(attr1.y));
        }
        """;

    [WarpFact]
    public void Inputs_read_in_part_are_narrowed_packed_and_linked_exactly()
    {
        var folder = Directory.CreateTempSubdirectory("fivestar-narrow").FullName;
        var workbench = new ShaderWorkbench(ShaderToolchain.Find(), folder);
        var trimmed = StageLinker.TrimInputs(NarrowConsumer);

        Assert.Contains("float2 a0_xyzw : TEXCOORD0;", trimmed, StringComparison.Ordinal);
        Assert.Contains("attr0.xy = pin.a0_xyzw;", trimmed, StringComparison.Ordinal);
        Assert.Contains("attr1.xy = pin.a1_xyzw;", trimmed, StringComparison.Ordinal);

        var pixel = workbench.Compile("ps_narrow", trimmed, "ps");
        var inputs = PsvSignatureParser.Parse(DxbcContainer.Parse(pixel).Find(PsvSignatureParser.ChunkCode)!.Data.Span).Inputs;
        Assert.Equal(1, inputs.Where(input => input.SemanticKind == PsvSemanticKind.Arbitrary).Max(input => input.StartRow + input.Rows));

        var linkedSource = StageLinker.Link(WideProducer, inputs);
        Assert.Contains("float2 p0_xyzw : TEXCOORD0;", linkedSource, StringComparison.Ordinal);

        using var device = new WarpDevice();
        var runner = new WarpRunner(device, UserDataBinding.RootConstants);
        var linked = workbench.Compile("vs_narrow", linkedSource, "vs");
        var result = runner.Graphics(Job(linked, pixel));

        Assert.Equal([1.5f, 2.5f, 3.5f, 4.5f], result.Pixel(0, Size / 2, Size / 2).Select(BitConverter.UInt32BitsToSingle));
    }

    [Fact]
    public void A_mesh_program_writing_at_export_hands_over_the_narrowed_output_after_each_write()
    {
        const string producer = """
            struct Out {
              float4 p0_xyzw : TEXCOORD0;
              float4 pos0 : SV_Position;
            };
            void main(uint in_gi : SV_GroupIndex, out vertices Out verts[128], out indices uint3 tris[128]) {
              verts[in_gi].p0_xyzw = float4(1, 2, 3, 4);
              verts[in_gi].pos0 = 0;
            }
            """;
        var input = new PsvElement("TEXCOORD", 0, 1, 0, 2, 0, true, PsvSemanticKind.Arbitrary, 3, 2);

        var linked = StageLinker.Link(producer, [input]);

        Assert.Contains("float2 p0_xyzw : TEXCOORD0;", linked, StringComparison.Ordinal);
        Assert.Contains("static float4 nar_p0_xyzw;", linked, StringComparison.Ordinal);
        Assert.Contains("nar_p0_xyzw = float4(1, 2, 3, 4); verts[in_gi].p0_xyzw = nar_p0_xyzw.xy;", linked, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pixel_input_the_producer_lacks_or_moves_needs_a_link()
    {
        PsvElement[] inputs = [Element("TEXCOORD", 0, row: 0), Element("ATTRLO", 3, row: 1)];
        PsvElement[] outputs = [Element("TEXCOORD", 0, row: 0), Element("COLOR", 0, row: 1)];

        Assert.False(StageLinker.Links(outputs, inputs));
        Assert.True(StageLinker.Links([.. outputs, Element("ATTRLO", 3, row: 1)], inputs));
        Assert.False(StageLinker.Links([Element("TEXCOORD", 0, row: 2), Element("ATTRLO", 3, row: 1)], inputs));
    }

    [Fact]
    public void Trimming_keeps_only_the_inputs_the_pixel_shader_reads()
    {
        const string pixel = """
            struct PSIn {
              float4 a0_xyzw : TEXCOORD0;
              float3 unused1_xyz : TEXCOORD1;
              float4 attrlo0 : ATTRLO0;
              float4 attrhi0 : ATTRHI0;
              float4 attrlo1 : ATTRLO1;
              bool front : SV_IsFrontFace;
            };
            float4 main(PSIn pin) : SV_Target0 {
              float4 attr0 = pin.a0_xyzw;
              float4 attrlo1 = pin.attrlo1;
              return attr0 + attrlo1;
            }
            """;

        var trimmed = StageLinker.TrimInputs(pixel);

        Assert.Contains("a0_xyzw : TEXCOORD0", trimmed, StringComparison.Ordinal);
        Assert.Contains("attrlo1 : ATTRLO1", trimmed, StringComparison.Ordinal);
        Assert.Contains("front : SV_IsFrontFace", trimmed, StringComparison.Ordinal);
        Assert.DoesNotContain("unused1_xyz", trimmed, StringComparison.Ordinal);
        Assert.DoesNotContain("ATTRLO0", trimmed, StringComparison.Ordinal);
        Assert.DoesNotContain("ATTRHI0", trimmed, StringComparison.Ordinal);
    }

    [Fact]
    public void Outputs_the_pixel_shader_does_not_read_can_leave_the_out_struct()
    {
        const string producer = """
            struct Out {
              float4 p0_xyzw : TEXCOORD0;
              float4 p1_xyzw : TEXCOORD1;
              float4 pos0 : SV_Position;
            };
            Out main() {
              Out o;
              o.p0_xyzw = 1;
              o.p1_xyzw = 2;
              o.pos0 = 0;
              return o;
            }
            """;

        var linked = StageLinker.Link(producer, [Element("TEXCOORD", 0, row: 0)], dropUnread: true);

        Assert.DoesNotContain("p1_xyzw : TEXCOORD1", linked, StringComparison.Ordinal);
        Assert.Contains("static float4 unread_p1_xyzw;", linked, StringComparison.Ordinal);
        Assert.Contains("unread_p1_xyzw = 2;", linked, StringComparison.Ordinal);
        Assert.Contains("pos0 : SV_Position", linked, StringComparison.Ordinal);
    }

    [Fact]
    public void A_paired_mesh_program_drops_both_lanes_writes_of_an_unread_output()
    {
        // One thread runs console lanes n and n + 32: the upper lane writes under in_gi too, so dropping sees both.
        const string producer = """
            struct Out {
              float4 p0_xyzw : TEXCOORD0;
              float4 p1_xyzw : TEXCOORD1;
              float4 pos0 : SV_Position;
            };
            [numthreads(64, 1, 1)]
            [outputtopology("triangle")]
            void main(uint in_t : SV_GroupIndex, out vertices Out verts[128], out indices uint3 tris[128]) {
              uint in_gi = (in_t >> 5) * 64u + (in_t & 31u), gi_h = in_gi + 32u;
              SetMeshOutputCounts(128, 0);
              verts[in_gi].p0_xyzw = 1;
              { uint in_gi = gi_h; verts[in_gi].p0_xyzw = 1; }
              verts[in_gi].p1_xyzw = 2;
              { uint in_gi = gi_h; verts[in_gi].p1_xyzw = 3; }
              verts[in_gi].pos0 = 0;
              { uint in_gi = gi_h; verts[in_gi].pos0 = 0; }
            }
            """;

        var linked = StageLinker.Link(producer, [Element("TEXCOORD", 0, row: 0)], dropUnread: true);

        Assert.DoesNotContain("p1_xyzw : TEXCOORD1", linked, StringComparison.Ordinal);
        Assert.DoesNotContain("].p1_xyzw", linked, StringComparison.Ordinal);
        Assert.Contains("unread_p1_xyzw = 2;", linked, StringComparison.Ordinal);
        Assert.Contains("{ uint in_gi = gi_h; unread_p1_xyzw = 3; }", linked, StringComparison.Ordinal);
    }

    // A parameter holding f16 pairs: channel x 1.0 (low) and 2.0 (high), channel y 3.0 and 4.0, at every vertex.
    private const string HalfProducer = """
        struct Out {
          float4 p0_xyzw : TEXCOORD0;
          float4 pos0 : SV_Position;
        };
        Out main(uint vid : SV_VertexID) {
          Out o;
          float2 uv = float2((vid << 1) & 2, vid & 2);
          o.p0_xyzw = asfloat(uint4(0x40003c00u, 0x44004200u, 0u, 0u));
          o.pos0 = float4(uv * float2(1, -1) + float2(-1, 1), 0, 1);
          return o;
        }
        """;

    private const string HalfConsumer = """
        struct PSIn {
          float2 attrlo0 : ATTRLO0;
          float2 attrhi0 : ATTRHI0;
        };
        uint4 main(PSIn pin) : SV_Target0 {
          float4 attrlo0 = 0; attrlo0.xy = pin.attrlo0;
          float4 attrhi0 = 0; attrhi0.xy = pin.attrhi0;
          return uint4(asuint(attrlo0.x), asuint(attrhi0.x), asuint(attrlo0.y), 0u);
        }
        """;

    [WarpFact]
    public void Packed_halves_interpolated_from_the_vertices_read_as_the_halves_do()
    {
        var folder = Directory.CreateTempSubdirectory("fivestar-halves").FullName;
        var workbench = new ShaderWorkbench(ShaderToolchain.Find(), folder);
        var packed = HalfPacking.Apply(HalfConsumer);

        Assert.Contains("nointerpolation uint2 attrpk0 : ATTRPK0;", packed, StringComparison.Ordinal);
        Assert.DoesNotContain(": ATTRLO0", packed, StringComparison.Ordinal);

        var pixel = workbench.Compile("ps_halves", packed, "ps");
        var inputs = PsvSignatureParser.Parse(DxbcContainer.Parse(pixel).Find(PsvSignatureParser.ChunkCode)!.Data.Span).Inputs;
        var linkedSource = StageLinker.Link(HalfProducer, inputs);
        Assert.Contains("o.lnk0 = asuint(lk).xy;", linkedSource, StringComparison.Ordinal);

        using var device = new WarpDevice();
        var runner = new WarpRunner(device, UserDataBinding.RootConstants);
        var result = runner.Graphics(Job(workbench.Compile("vs_halves", linkedSource, "vs"), pixel));
        var values = result.Pixel(0, Size / 2, Size / 2).Select(BitConverter.UInt32BitsToSingle).ToArray();

        Assert.Equal(1f, values[0], 5);
        Assert.Equal(2f, values[1], 5);
        Assert.Equal(3f, values[2], 5);
    }

    [Fact]
    public void Halves_are_packed_only_when_a_mesh_program_could_not_export_the_inputs()
    {
        Assert.Equal(HalfConsumer, HalfPacking.ApplyOverBudget(HalfConsumer));

        var members = string.Concat(Enumerable.Range(1, 15).Select(index => $"  float4 a{index}_xyzw : TEXCOORD{index};\n"));
        var wide = HalfConsumer.Replace("struct PSIn {\n", "struct PSIn {\n" + members, StringComparison.Ordinal);
        var packed = HalfPacking.ApplyOverBudget(wide);

        Assert.Contains("nointerpolation uint2 attrpk0 : ATTRPK0;", packed, StringComparison.Ordinal);
        Assert.Contains("float3 vw_bary : SV_Barycentrics;", packed, StringComparison.Ordinal);
        Assert.Contains("attrhi0.xy = (pin.vw_bary.x * f16tof32(GetAttributeAtVertex(pin.attrpk0, 0) >> 16)", packed, StringComparison.Ordinal);
    }

    [Fact]
    public void Halves_are_packed_when_the_inputs_pass_the_input_registers()
    {
        Assert.Equal(HalfConsumer, HalfPacking.ApplyOverRegisters(HalfConsumer));

        var members = string.Concat(Enumerable.Range(1, 30).Select(index => $"  float4 a{index}_xyzw : TEXCOORD{index};\n"));
        var wide = HalfConsumer.Replace("struct PSIn {\n", "struct PSIn {\n" + members, StringComparison.Ordinal);

        Assert.Contains("nointerpolation uint2 attrpk0 : ATTRPK0;", HalfPacking.ApplyOverRegisters(wide), StringComparison.Ordinal);
    }

    [Fact]
    public void A_mesh_program_past_its_output_limit_compiles_without_its_last_outputs()
    {
        var members = string.Concat(Enumerable.Range(0, 16).Select(index => $"  float4 param{index} : TEXCOORD{index};\n"));
        var writes = string.Concat(Enumerable.Range(0, 16).Select(index => $"  verts[in_gi].param{index} = {index};\n"));
        var producer = $"struct Out {{\n{members}  float4 pos0 : SV_Position;\n}};\n"
            + "void main(uint in_gi : SV_GroupIndex, out vertices Out verts[128], out indices uint3 tris[128], out primitives MSPrim prims[128]) {\n"
            + $"{writes}  verts[in_gi].pos0 = 0;\n}}\n";

        var fitted = StageLinker.FitMeshOutputs(producer);

        // 4 + 14 x 4 scalars per vertex and one per primitive fit 32 KB; 4 + 15 x 4 do not.
        Assert.DoesNotContain("param15 : TEXCOORD15", fitted, StringComparison.Ordinal);
        Assert.Contains("unread_param15 = 15;", fitted, StringComparison.Ordinal);
        Assert.Contains("unread_param14 = 14;", fitted, StringComparison.Ordinal);
        Assert.Contains("param13 : TEXCOORD13", fitted, StringComparison.Ordinal);
        Assert.Contains("pos0 : SV_Position", fitted, StringComparison.Ordinal);
        Assert.Equal(fitted, StageLinker.FitMeshOutputs(fitted));
    }

    [Fact]
    public void A_mesh_program_that_fits_only_without_cull_flags_culls_by_degenerate_indices()
    {
        var members = string.Concat(Enumerable.Range(0, 15).Select(index => $"  float4 param{index} : TEXCOORD{index};\n"));
        var producer = $"struct Out {{\n{members}  float4 pos0 : SV_Position;\n}};\n"
            + "void main(uint in_gi : SV_GroupIndex, out vertices Out verts[128], out indices uint3 tris[128], out primitives MSPrim prims[128]) {\n"
            + "  tris[in_gi] = uint3(0u, 1u, 2u); prims[in_gi].cull = in_gi > 3u;\n}\n";

        var fitted = StageLinker.FitMeshOutputs(producer);

        Assert.Contains("param14 : TEXCOORD14", fitted, StringComparison.Ordinal);
        Assert.DoesNotContain("out primitives", fitted, StringComparison.Ordinal);
        Assert.Contains("if (in_gi > 3u) { tris[in_gi] = uint3(0u, 0u, 0u); }", fitted, StringComparison.Ordinal);
    }

    private static PsvElement Element(string name, int index, int row)
    {
        return new PsvElement(name, index, 1, row, 4, 0, true, PsvSemanticKind.Arbitrary, 3, 2);
    }

    private static GraphicsJob Job(byte[] vertex, byte[] pixel)
    {
        return new GraphicsJob(vertex, pixel, Framebuffer.Fullscreen(1, Size, Size, isFloat: false), new Bindings());
    }
}
