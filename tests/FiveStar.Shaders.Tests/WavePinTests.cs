// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Containers;
using FiveStar.Shaders.Hardware;
using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Translation;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// Which compute programs the translator pins with [WaveSize(n)]. A wave32 program with any wave operation is pinned to
/// 32 lanes: in a 64-lane hardware wave (AMD may run an unpinned compute shader so) lanes 32..63 read their mask bits
/// from the half the console has not, and a loop that runs until its mask is empty never ends (a retail game's TAA
/// resolve, the GPU removed after 2 s). A program without wave operations
/// stays unpinned.
/// </summary>
public sealed class WavePinTests : IClassFixture<WarpFixture>
{
    // A loop until no lane is left in s4, the way the console compiler writes one: v_cmpx narrows EXEC, s_andn2 takes
    // the lanes that left out of the loop mask and its SCC says whether one stays.
    private const string MaskLoop = """
        s_mov_b32 s4, exec_lo
        s_branch 1
        s_and_b32 exec_lo, s3, s4
        v_add_nc_u32_e32 v1, 64, v1
        v_cmpx_lt_i32_e32 0x63, v1
        s_andn2_b32 s4, s4, exec_lo
        s_cbranch_scc1 65531
        s_mov_b32 exec_lo, s3
        """;

    private readonly WarpFixture _fixture;

    public WavePinTests(WarpFixture fixture)
    {
        _fixture = fixture;
    }

    [WarpTheory]
    [InlineData("pin_mask_loop", MaskLoop, 32, 64, "[WaveSize(32)]")]
    [InlineData("pin_no_wave_op", "v_add_nc_u32_e32 v1, 64, v1", 32, 64, null)]
    public void A_wave32_compute_program_with_wave_operations_is_pinned_to_32_lanes(string name, string code, int wave, int threads, string? pin)
    {
        var hlsl = Translate(name, code, wave, threads);

        if (pin is null)
        {
            Assert.DoesNotContain("[WaveSize(", hlsl, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"{pin}\n[numthreads(", hlsl, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A wave64 program whose group of 33 to 64 threads shares groupshared memory (CS_MaterialTiles: lane 0 zeroes the
    /// tile mask, every lane ORs its texel's class bits in, lane 0 stores it) is pinned to 64 lanes, so 32-lane hardware
    /// runs its group-wave variant with barriers instead of two racing waves; 32 threads or no LDS stay unpinned.
    /// </summary>
    [Theory]
    [InlineData(64, 64, true, "[WaveSize(64)]")]
    [InlineData(64, 32, true, null)]
    [InlineData(64, 64, false, null)]
    [InlineData(64, 128, true, null)]
    public void A_wave64_group_sharing_lds_is_pinned_to_64_lanes(int wave, int threads, bool lds, string? pin)
    {
        string groupshared = lds ? "groupshared uint g_lds[2];\n" : string.Empty;
        string hlsl = $"{groupshared}[numthreads({threads}, 1, 1)]\nvoid main(uint in_gi : SV_GroupIndex) {{\n  if (in_gi == 0u) g_lds[0] = 0u;\n  uint _o = 0; InterlockedOr(g_lds[0], 1u << in_gi, _o);\n}}\n";

        string pinned = HlslTranslator.PinWaveSize(hlsl, wave, threads);

        if (pin is null)
        {
            Assert.Equal(hlsl, pinned);
        }
        else
        {
            Assert.Contains($"{pin}\n[numthreads(", pinned, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A wave64 program whose group holds several console waves, shares groupshared memory and counts or ranks a wave's
    /// lanes (CS_WriteRasterClassificationResults: each wave's count in LDS under thread / 64, each lane's slot its rank)
    /// is pinned to 64 lanes, so 32-lane hardware runs its superstep form; without LDS, or with LDS but no count or rank,
    /// it stays unpinned.
    /// </summary>
    [Theory]
    [InlineData(true, "s0 = vw_count(m_s0);", "[WaveSize(64)]")]
    [InlineData(true, "v37 = countbits(s0 & (vw_lane() < 32 ? ((1u << vw_lane()) - 1u) : 0xffffffffu)) + 0x0u;", "[WaveSize(64)]")]
    [InlineData(false, "s0 = vw_count(m_s0);", null)]
    [InlineData(true, "if (vw_any(active)) { v1 = 0u; }", null)]
    public void A_wave64_program_counting_waves_into_lds_is_pinned_to_64_lanes(bool lds, string aggregate, string? pin)
    {
        string groupshared = lds ? "groupshared uint g_lds[825];\n" : string.Empty;
        string hlsl = $"{groupshared}[numthreads(1024, 1, 1)]\nvoid main(uint in_gi : SV_GroupIndex) {{\n  {aggregate}\n  g_lds[in_gi >> 6] = s0;\n}}\n";

        string pinned = HlslTranslator.PinWaveSize(hlsl, 64, 1024);

        if (pin is null)
        {
            Assert.Equal(hlsl, pinned);
        }
        else
        {
            Assert.Contains($"{pin}\n[numthreads(", pinned, StringComparison.Ordinal);
        }
    }

    /// <summary>The wave-count pin is the only one such a program has: unpinned, it is not pinned again without that rule.</summary>
    [Fact]
    public void A_wave_count_pin_comes_off_as_the_only_pin()
    {
        string hlsl = "groupshared uint g_lds[825];\n[numthreads(1024, 1, 1)]\nvoid main(uint in_gi : SV_GroupIndex) {\n  s0 = vw_count(m_s0);\n  g_lds[in_gi >> 6] = s0;\n}\n";

        string pinned = HlslTranslator.PinWaveSize(hlsl, 64, 1024);

        Assert.Equal(hlsl, HlslTranslator.Unpin(pinned));
    }

    private string Translate(string name, string code, int wave, int threads)
    {
        var assembled = _fixture.Workbench.Assemble(name, $"s_mov_b32 s3, exec_lo\n{code}\ns_endpgm", wave);
        var compute = new ComputeConfig
        {
            Rsrc2 = 0,
            ScratchEnable = false,
            GroupSizeEnable = false,
            ThreadIdComponentCount = 1,
            LdsBlocks = 0,
            NumThreads = new ThreadGroupSize(threads, 1, 1),
            GroupIdSgprs = [],
        };
        var config = new ShaderConfig { Stage = HardwareStage.Compute, WaveSize = wave, Compute = compute };
        var program = new ShaderProgram(ShaderStage.Compute, assembled.Instructions, assembled.Code, ShaderSignatures.None, config, null);

        return HlslTranslator.Translate(program, new TranslationOptions(StructuredControlFlow: true, PinWaveSize: true, EmulateWaveSize: true)).Hlsl;
    }
}
