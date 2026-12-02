// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Translation;
using FiveStar.Shaders.Translation.Waves;
using Xunit;

namespace FiveStar.Shaders.Tests;

public sealed class PairedLanesTests
{
    // The emulated native form of a two-wave mesh program, as the translator writes it, cut to the shapes that matter:
    // a count read at the first active lane (the terrain programs' meshlet header), a branch on "any lane", a lane mask
    // restored from scalars, the allocation and a vertex written at in_gi.
    private const string Native = """
        // program wave 64; console results on hardware waves >= 64 lanes
        #define VW_WAVE 64
        #define VW_EMULATE 1
        #define VW_GROUP_LANES 1
        #include "rdna_prelude.hlsli"
        groupshared uint g_ms_nv, g_ms_np, g_ms_alloc;
        groupshared uint g_ms_live[3];
        struct Out {
          float4 pos0 : SV_Position;
        };
        struct MSPrim { bool cull : SV_CullPrimitive; };
        [numthreads(128, 1, 1)]
        [outputtopology("triangle")]
        void main(uint3 in_gid : SV_GroupID, uint in_gi : SV_GroupIndex, out vertices Out verts[128], out indices uint3 tris[128], out primitives MSPrim prims[128]) {
          if (in_gi == 0) { g_ms_nv = 0; g_ms_np = 0; g_ms_alloc = 0; }
          g_vw_lane = in_gi & (VW_WAVE - 1u);
          uint s0 = 0, s4 = 0, s5 = 0, s_m0 = 0, v0 = 0, v1 = 0;
          bool active = true, scc = false, m_s0 = false;
          uint pc = 0, pc_resume = 0;
          [loop] while (pc < PC_YIELD) {
            switch (pc) {
            case 0x0: {
              v0 = select(active, (uint)(in_gi & 63u), v0);
              v1 = select(active, (uint)(v0 + 0x1u), v1);
              s0 = readfirstlane(v1, active);
              m_s0 = active && (v0 < 0x8u);
              uint _t1 = vw_ballot(m_s0).x;
              s4 = _t1;
              s5 = vw_read(v1, 0x25u);
              s5 = vw_count(m_s0);
              if (vw_lane() == 0x25u) v1 = s0;
              active = lane_bit(s4, s5);
              if (vw_any(active)) {
                s_m0 = s0 | (s0 << 12);
                if (WaveIsFirstLane()) { g_ms_nv = s_m0 & 0xfffu; g_ms_np = (s_m0 >> 12) & 0xfffu; g_ms_alloc = 1; }
              }
              if (active) { float4 _e = float4(asfloat(v1), 0, 0, 1); verts[in_gi].pos0 = _e; }
              pc = PC_END;
            } break;
            default: pc = PC_END; break;
            }
          }
          SetMeshOutputCounts(min(g_ms_nv, 128u), min(g_ms_np, 128u));
        }
        """;

    [Fact]
    public void A_program_runs_two_console_lanes_per_thread_with_its_wave_operations_over_both()
    {
        var (paired, reason) = PairedLanes.Rewrite(Native);

        Assert.Null(reason);
        Assert.NotNull(paired);
        Assert.StartsWith(TranslationOptions.PairedLanesComment, paired, StringComparison.Ordinal);
        Assert.Contains("[numthreads(64, 1, 1)]", paired, StringComparison.Ordinal);
        Assert.Contains("uint in_t : SV_GroupIndex", paired, StringComparison.Ordinal);

        Assert.Contains("v0_h = select(active_h, (uint)(gi_h & 63u), v0_h);", paired, StringComparison.Ordinal);
        Assert.Contains("s0 = pr_first(v1, v1_h, active, active_h);", paired, StringComparison.Ordinal);
        Assert.Contains("uint _t1 = pr_ballot(m_s0, m_s0_h).x;", paired, StringComparison.Ordinal);
        Assert.Contains("active_h = pr_bit(s4, s5, g_pr_l + 32u);", paired, StringComparison.Ordinal);

        Assert.Contains("s5 = pr_read(v1, v1_h, 0x25u);", paired, StringComparison.Ordinal);
        Assert.Contains("s5 = pr_count(m_s0, m_s0_h);", paired, StringComparison.Ordinal);
        Assert.Contains("if ((g_pr_l + 32u) == 0x25u) v1_h = s0;", paired, StringComparison.Ordinal);
        Assert.Contains("if (pr_any(active, active_h)) {", paired, StringComparison.Ordinal);
        Assert.Contains("{ uint in_gi = gi_h; if (active_h) { float4 _e = float4(asfloat(v1_h), 0, 0, 1); verts[in_gi].pos0 = _e; } }", paired, StringComparison.Ordinal);

        // A scalar register is the console wave's: one value, written once.
        Assert.DoesNotMatch(@"\bs0_h\b", paired);
        Assert.DoesNotMatch(@"\bs_m0_h\b", paired);
    }

    [Theory]
    [InlineData("groupshared uint g_ms_live[3];", "groupshared uint g_ms_live[3];\ngroupshared uint g_lds[64];", "shares memory")]
    [InlineData("s0 = readfirstlane(v1, active);", "s0 = vw_read(v1, v0);", "vw_read of a lane each lane picks")]
    [InlineData("m_s0 = active && (v0 < 0x8u);", "if (active) s0 = readfirstlane(v1, active);", "wave operation under a lane's own condition")]
    [InlineData("if (vw_any(active)) {", "if (active) {", "branch on a lane's own value")]
    [InlineData("pc = PC_END;\n    } break;", "pc = PC_END; return;\n    } break;", "returns early")]
    [InlineData("[numthreads(128, 1, 1)]", "[numthreads(96, 1, 1)]", "not whole console waves")]
    [InlineData("#define VW_GROUP_LANES 1", "#define VW_GROUP_LANES 0", "not the emulated form")]
    public void A_program_the_form_cannot_pair_exactly_keeps_the_superstep_form(string from, string to, string why)
    {
        var program = Native.Replace(from, to, StringComparison.Ordinal);

        var (paired, reason) = PairedLanes.Rewrite(program);

        Assert.NotEqual(Native, program);
        Assert.Null(paired);
        Assert.Contains(why, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_replay_form_of_a_paired_program_stores_both_lanes_vertices()
    {
        var (paired, _) = PairedLanes.Rewrite(Native);

        var compute = MeshComputeFallback.ReplayRewrite(paired!, 1, 1, 0);

        Assert.Contains("uint in_t : SV_GroupIndex", compute, StringComparison.Ordinal);
        Assert.DoesNotContain("return;", compute, StringComparison.Ordinal);
        Assert.Contains("{ uint in_gi = gi_h; if (active_h) { float4 _e = float4(asfloat(v1_h), 0, 0, 1); vo_h.pos0 = _e; } }", compute, StringComparison.Ordinal);
        Assert.Contains("if (gi_h < g_ms_nv)", compute, StringComparison.Ordinal);
        Assert.Contains("asuint(vo_h.pos0)", compute, StringComparison.Ordinal);
    }
}
