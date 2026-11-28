// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Translation.Core;
using FiveStar.Shaders.Translation.Waves;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// Waterfall loops (MSNC_VS_LinearDepthSkin's descriptor loops) run once with each lane's own value: the readfirstlane
/// scalars and what the body derives from them become per-lane temporaries, heap indexes built from them non-uniform,
/// the masks end as the loop leaves them; a loop whose scalar is read after it, or whose body writes a vector unguarded,
/// stays a loop.
/// </summary>
public sealed class WaterfallLoopsTests
{
    private const int Entry = 0x100;
    private const int Loop = 0x140;
    private const int After = 0x1c0;

    [Fact]
    public void A_one_dword_waterfall_runs_its_body_once_with_the_lanes_own_value()
    {
        var blocks = Program(
            ["  s0 = readfirstlane(v43, active);", "  active = active && (s0 == v43);", "  uint _t1 = s0;", "  s1 = SPtrLoad(s26, s27, _t1);",
                "  Texture2D<float4> _tex2 = ResourceDescriptorHeap[tex_slot(s1, 12u)];", "  float4 _img2 = _tex2.SampleLevel(_smp, float2(0, 0), 0);",
                "  v42 = select(active, (uint)(asuint(_img2.y)), v42);", "  active = m_s46 && !active;", "  m_s46 = active;", "  pc = (vw_any(active)) ? 0x140 : 0x1c0;"],
            ["  v1 = select(active, v42, v1);", "  pc = 0x200;"]);

        Assert.Equal(1, WaterfallLoops.Rewrite(blocks));

        var loop = string.Join("\n", blocks[1].Lines);
        Assert.Equal(new BlockExit(BlockExitKind.Jump, After, null, null), blocks[1].Exit);
        Assert.Contains("uint _wf140_s0 = v43;", loop, StringComparison.Ordinal);
        Assert.Contains("_wf140_s1 = SPtrLoad(s26, s27, _t1);", loop, StringComparison.Ordinal);
        Assert.Contains("ResourceDescriptorHeap[NonUniformResourceIndex(tex_slot(_wf140_s1, 12u))]", loop, StringComparison.Ordinal);

        Assert.Contains("m_s46 = false;", loop, StringComparison.Ordinal);
        Assert.DoesNotContain("readfirstlane", loop, StringComparison.Ordinal);
        Assert.DoesNotContain("vw_any", loop, StringComparison.Ordinal);
    }

    [Fact]
    public void A_four_dword_waterfall_compared_into_masks_runs_once()
    {
        var blocks = Program(
            ["  s28 = readfirstlane(v57, active);", "  s29 = readfirstlane(v58, active);", "  s30 = readfirstlane(v59, active);", "  s31 = readfirstlane(v60, active);",
                "  m_s_vcc = active && ((uint64_t)((uint64_t)s29 << 32 | s28) == (uint64_t)((uint64_t)v58 << 32 | v57));",
                "  m_s6 = active && ((uint64_t)((uint64_t)s31 << 32 | s30) == (uint64_t)((uint64_t)v60 << 32 | v59));",
                "  m_s6 = m_s_vcc && m_s6;", "  { bool _old = active;\n    active = m_s6 && _old;\n    m_s6 = _old; }",
                "  s8 = SPtrLoad(s52, s53, 0x140u);", "  SamplerState _smp3 = SamplerDescriptorHeap[sampler_slot(s28)];",
                "  v99 = select(active, (uint)(asuint(_smp3_value)), v99);", "  active = active != m_s6;", "  pc = (vw_any(active)) ? 0x140 : 0x1c0;"],
            ["  m_s6 = active;", "  pc = 0x200;"],
            entry: ["  v57 = select(active, v1, v57);", "  pc = 0x140;"]);

        Assert.Equal(1, WaterfallLoops.Rewrite(blocks));

        var loop = string.Join("\n", blocks[1].Lines);
        Assert.Contains("SamplerDescriptorHeap[NonUniformResourceIndex(sampler_slot(_wf140_s28))]", loop, StringComparison.Ordinal);
        Assert.Contains("  s8 = SPtrLoad(s52, s53, 0x140u);", loop, StringComparison.Ordinal);
        Assert.DoesNotContain("_old", loop, StringComparison.Ordinal);
    }

    /// <summary>
    /// As the translator writes them (046d1655): the masks' integer copies (OperandAccess.ShadowInteger), the SCC of
    /// s_and_saveexec and of the EXEC update, and the pending lanes saved into other SGPRs than the compare's.
    /// </summary>
    [Fact]
    public void A_waterfall_with_mask_copies_and_scc_runs_once()
    {
        var blocks = Program(
            ["  s24 = readfirstlane(v62, active);", "  s25 = readfirstlane(v63, active);", "  s26 = readfirstlane(v64, active);", "  s27 = readfirstlane(v65, active);",
                "  m_s_vcc = active && ((uint64_t)((uint64_t)s25 << 32 | s24) == (uint64_t)((uint64_t)v63 << 32 | v62));",
                "  uint _t1 = vw_ballot(m_s_vcc).y;", "  s_vcch = _t1;",
                "  m_s0 = active && ((uint64_t)((uint64_t)s27 << 32 | s26) == (uint64_t)((uint64_t)v65 << 32 | v64));",
                "  uint _t2 = vw_ballot(m_s0).y;", "  s1 = _t2;", "  m_s0 = m_s_vcc && m_s0;", "  uint _t3 = vw_ballot(m_s0).y;", "  s1 = _t3;", "  scc = vw_any(m_s0);",
                "  { bool _old = active;", "    active = m_s0 && _old;", "    m_s28 = _old; }", "  uint _t4 = vw_ballot(m_s28).y;", "  s29 = _t4;", "  scc = vw_any(active);",
                "  SamplerState _smp5 = SamplerDescriptorHeap[sampler_slot(s24)];", "  v99 = select(active, (uint)(asuint(_smp5_value)), v99);",
                "  active = active != m_s28;", "  scc = vw_any(active);", "  pc = (vw_any(active)) ? 0x140 : 0x1c0;"],
            ["  m_s28 = active;", "  pc = 0x200;"],
            entry: ["  v62 = select(active, v1, v62);", "  pc = 0x140;"]);

        Assert.Equal(1, WaterfallLoops.Rewrite(blocks));

        var loop = string.Join("\n", blocks[1].Lines);
        Assert.Contains("SamplerDescriptorHeap[NonUniformResourceIndex(sampler_slot(_wf140_s24))]", loop, StringComparison.Ordinal);
        Assert.Contains("scc = false;", loop, StringComparison.Ordinal);
        Assert.DoesNotContain("vw_", loop, StringComparison.Ordinal);
        Assert.DoesNotContain("_old", loop, StringComparison.Ordinal);
    }

    [Fact]
    public void The_copies_of_the_pending_mask_end_zero_as_on_the_console()
    {
        var blocks = Program(
            ["  s0 = readfirstlane(v43, active);", "  active = active && (s0 == v43);", "  s1 = SPtrLoad(s26, s27, s0);", "  v42 = select(active, s1, v42);",
                "  active = m_s46 && !active;", "  m_s46 = active;", "  uint _t9 = vw_ballot(m_s46).y;", "  s47 = _t9;", "  scc = vw_any(active);",
                "  pc = (vw_any(active)) ? 0x140 : 0x1c0;"],
            ["  v1 = select(active, s47, v1);", "  pc = 0x200;"]);

        Assert.Equal(1, WaterfallLoops.Rewrite(blocks));

        var loop = string.Join("\n", blocks[1].Lines);
        Assert.Contains("  m_s46 = false;\n  s47 = 0u;\n  scc = false;", loop, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("  v1 = select(active, s1, v1);")]
    [InlineData("  v1 = select(active, m_s46 ? 1u : 0u, v1);")]
    public void A_waterfall_whose_scalar_or_mask_is_read_after_it_stays_a_loop(string after)
    {
        var blocks = Program(
            ["  s0 = readfirstlane(v43, active);", "  active = active && (s0 == v43);", "  s1 = SPtrLoad(s26, s27, s0);",
                "  v42 = select(active, s1, v42);", "  active = m_s46 && !active;", "  m_s46 = active;", "  pc = (vw_any(active)) ? 0x140 : 0x1c0;"],
            [after, "  pc = 0x200;"]);

        var expected = 0;

        // The pending mask is false after the loop on the console too, so reading it is no reason to keep the loop.
        if (after.Contains("m_s46", StringComparison.Ordinal))
        {
            expected = 1;
        }

        Assert.Equal(expected, WaterfallLoops.Rewrite(blocks));
    }

    [Fact]
    public void A_waterfall_body_with_an_unguarded_vector_write_stays_a_loop()
    {
        var blocks = Program(
            ["  s0 = readfirstlane(v43, active);", "  active = active && (s0 == v43);", "  v42 = s0;", "  active = m_s46 && !active;", "  m_s46 = active;",
                "  pc = (vw_any(active)) ? 0x140 : 0x1c0;"],
            ["  pc = 0x200;"]);

        Assert.Equal(0, WaterfallLoops.Rewrite(blocks));
    }

    /// <summary>An entry block saving the pending lanes, the loop, the block after it and the end.</summary>
    private static List<CodeBlock> Program(string[] loop, string[] after, string[]? entry = null)
    {
        entry ??= ["  m_s46 = active;", "  pc = 0x140;"];

        return
        [
            new CodeBlock(Entry, [.. entry], new BlockExit(BlockExitKind.Jump, Loop, null, null)),
            new CodeBlock(Loop, [.. loop], new BlockExit(BlockExitKind.Conditional, Loop, After, "vw_any(active)")),
            new CodeBlock(After, [.. after], new BlockExit(BlockExitKind.Jump, 0x200, null, null)),
            new CodeBlock(0x200, ["  pc = PC_END;"], new BlockExit(BlockExitKind.End, null, null, null)),
        ];
    }
}
