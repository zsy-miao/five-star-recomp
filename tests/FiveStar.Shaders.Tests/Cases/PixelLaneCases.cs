// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Numerics;
using FiveStar.Shaders.Tests.Reference;
using FiveStar.Shaders.Tests.Warp;

namespace FiveStar.Shaders.Tests.Cases;

/// <summary>
/// Pixel-shader cases for cross-lane operations, EXEC and helper lanes. Expected values use the PC wave layout from the
/// probe (<see cref="PixelContext.Wave"/>): on WARP a wave is one 2x2 quad, on a 32-lane GPU it holds eight quads.
/// </summary>
public static class PixelLaneCases
{
    // value = x + 16 * y, the per-pixel input of the cross-lane cases.
    private const string PixelValue = """
        v_cvt_u32_f32_e32 v10, v2
        v_cvt_u32_f32_e32 v11, v3
        v_lshl_add_u32 v12, v11, 4, v10
        """;

    public static IEnumerable<PixelCase> All()
    {
        return
        [
            QuadPermutes(),
            CarryDppSdwa(),
            LaneCount(),
            ExecFromScalar(),
            ExecRunOfWrites(),
            WholeQuadMode(),
            ReadFirstLane(),
            MaskAsInteger(),
            RowShift(),
            HelperExecInitial(),
            HelperExecWholeQuad(),
            WholeWaveReductions(),
            WholeWaveNetworks(),
        ];
    }

    // The wave reductions of the tiled-lighting pixel programs (the minimum and maximum of their light ranges), as
    // compiled: lanes without a pixel hold the identity, each step folds two aligned halves (pairs, quads, eights with
    // dpp8, sixteens with row_mirror, the rows with permlanex16) and lane 0 holds the wave's result. A partial result
    // travels through fixed lanes: with three quads in a 32-lane wave (the corner draw) the quad in lanes 8-11 reaches
    // lane 0 only through lanes 12-15, which hold no pixel. Three keys, so each quad alone holds one of the results.
    private static PixelCase WholeWaveNetworks()
    {
        const string Keys = PixelValue + """

            v_lshl_add_u32 v17, v10, 4, v11
            s_or_saveexec_b32 s10, -1
            v_cndmask_b32_e64 v13, -1, v12, s10
            v_cndmask_b32_e64 v15, 0, v12, s10
            v_cndmask_b32_e64 v18, 0, v17, s10
            """;
        const string Results = """

            s_mov_b32 exec_lo, s10
            v_mov_b32 v20, s4
            v_mov_b32 v21, s6
            v_mov_b32 v22, s7
            """;
        var program = Keys + Network("min", 13, 14, 4) + Network("max", 15, 16, 6) + Network("max", 18, 19, 7) + Results;

        return new PixelCase("whole_wave_networks", program, 3, pixel =>
        {
            var live = Enumerable.Range(0, pixel.WaveSize).Select(pixel.WavePixel).OfType<(int X, int Y)>().ToList();

            if (live.Count == 0)
            {
                return null;
            }

            if (pixel.WaveSize < 32)
            {
                // The eights and rows are missing lanes there (the program's floor is its wave): not console results.
                return [Expected.Any, Expected.Any, Expected.Any];
            }

            return [live.Min(Value), live.Max(Value), live.Max(other => (uint)((16 * other.X) + other.Y))];
        })
        { CornerCoverage = true };
    }

    /// <summary>One reduction network over <c>v{value}</c> (temporary <c>v{other}</c>), its result in <c>s{result}</c>.</summary>
    private static string Network(string operation, int value, int other, int result)
    {
        return $"""

            v_{operation}_u32_dpp v{value}, v{value}, v{value} dpp8:[1,0,3,2,5,4,7,6]
            v_{operation}_u32_dpp v{value}, v{value}, v{value} dpp8:[2,2,0,0,6,6,4,4]
            v_{operation}_u32_dpp v{value}, v{value}, v{value} dpp8:[4,4,4,4,0,0,0,0]
            v_{operation}_u32_dpp v{value}, v{value}, v{value} row_mirror row_mask:0xf bank_mask:0xf bound_ctrl:1
            v_permlanex16_b32 v{other}, v{value}, 0, 0
            v_{operation}_u32_e32 v{value}, v{other}, v{value}
            v_readlane_b32 s{result}, v{value}, 0
            """;
    }

    // Whole-wave-mode minimum and sum of x + 16 * y, as compiled wave reductions do: lanes without a pixel hold the
    // identity (-1, 0). After the quad steps, permlanex16 brings lane 16's quad to lane 0 and readlane 20 adds the quad of
    // lanes 20-23: the result covers lanes 0-3 and 16-23. On a 4-lane wave those lanes are missing, so the result is the
    // quad's, as on a console wave holding only this quad.
    private static PixelCase WholeWaveReductions()
    {
        const string Program = PixelValue + """

            s_mov_b32 s2, 0
            s_mov_b32 s3, 0
            s_or_saveexec_b32 s10, -1
            v_cndmask_b32_e64 v13, -1, v12, s10
            v_cndmask_b32_e64 v15, 0, v12, s10
            v_mov_b32_dpp v14, v13 quad_perm:[1,0,3,2] row_mask:0xf bank_mask:0xf
            v_mov_b32_dpp v16, v15 quad_perm:[1,0,3,2] row_mask:0xf bank_mask:0xf
            v_min_u32_e32 v13, v13, v14
            v_add_nc_u32_e32 v15, v15, v16
            v_mov_b32_dpp v14, v13 quad_perm:[2,3,0,1] row_mask:0xf bank_mask:0xf
            v_mov_b32_dpp v16, v15 quad_perm:[2,3,0,1] row_mask:0xf bank_mask:0xf
            v_min_u32_e32 v13, v13, v14
            v_add_nc_u32_e32 v15, v15, v16
            v_readlane_b32 s5, v13, 20
            v_readlane_b32 s7, v15, 20
            v_permlanex16_b32 v14, v13, s2, s3
            v_permlanex16_b32 v16, v15, s2, s3
            v_min_u32_e32 v13, v13, v14
            v_add_nc_u32_e32 v15, v15, v16
            v_readlane_b32 s4, v13, 0
            v_readlane_b32 s6, v15, 0
            s_min_u32 s4, s4, s5
            s_add_u32 s6, s6, s7
            s_mov_b32 exec_lo, s10
            v_mov_b32 v20, s4
            v_mov_b32 v21, s6
            """;

        return new PixelCase("whole_wave_reductions", Program, 2, pixel =>
        {
            int[] lanes = [0, 1, 2, 3, 16, 17, 18, 19, 20, 21, 22, 23];
            var values = lanes.Select(pixel.WavePixel).OfType<(int X, int Y)>().Select(Value).ToList();

            return [values.Min(), values.Aggregate(0u, (sum, value) => sum + value)];
        });
    }

    private static uint Value(PixelContext pixel, int slot)
    {
        return Value(pixel.QuadPixel(slot));
    }

    private static uint Value((int X, int Y) pixel)
    {
        return (uint)(pixel.X + (16 * pixel.Y));
    }

    // x + 16 * y read across the 2x2 pixel quad with DPP quad_perm and ds_swizzle QUAD_PERM.
    private static PixelCase QuadPermutes()
    {
        const string Program = PixelValue + """

            v_mov_b32_dpp v20, v12 quad_perm:[1,0,3,2] row_mask:0xf bank_mask:0xf
            v_mov_b32_dpp v21, v12 quad_perm:[2,3,0,1] row_mask:0xf bank_mask:0xf
            v_mov_b32_dpp v22, v12 quad_perm:[0,0,0,0] row_mask:0xf bank_mask:0xf
            v_add_nc_u32_dpp v23, v12, v12 quad_perm:[3,2,1,0] row_mask:0xf bank_mask:0xf
            ds_swizzle_b32 v24, v12 offset:swizzle(QUAD_PERM,1,0,3,2)
            ds_swizzle_b32 v25, v12 offset:swizzle(QUAD_PERM,3,3,1,0)
            s_waitcnt lgkmcnt(0)
            v_mov_b32 v26, v12
            """;

        return new PixelCase("quad_dpp_swizzle", Program, 7, pixel =>
        {
            var slot = (pixel.X & 1) | ((pixel.Y & 1) << 1);
            var own = Value(pixel, slot);

            uint Read(int[] pattern) => Value(pixel, CrossLane.QuadPermute(slot, pattern));

            return [Read([1, 0, 3, 2]), Read([2, 3, 0, 1]), Read([0, 0, 0, 0]), Read([3, 2, 1, 0]) + own, Read([1, 0, 3, 2]), Read([3, 3, 1, 0]), own];
        });
    }

    // A carry add lists vcc before its sources (v_add_co_ci_u32 v20, vcc_lo, v12, v12, vcc_lo): the DPP lane read and
    // the SDWA select apply to src0, not to vcc.
    private static PixelCase CarryDppSdwa()
    {
        const string Program = PixelValue + """

            s_mov_b32 vcc_lo, 0
            v_add_co_ci_u32_dpp v20, vcc_lo, v12, v12, vcc_lo quad_perm:[1,0,3,2] row_mask:0xf bank_mask:0xf
            v_lshlrev_b32 v15, 8, v12
            s_mov_b32 vcc_lo, -1
            v_add_co_ci_u32_sdwa v21, vcc_lo, v15, v12, vcc_lo dst_sel:DWORD dst_unused:UNUSED_PAD src0_sel:BYTE_1 src1_sel:DWORD
            """;

        return new PixelCase("carry_dpp_sdwa", Program, 2, pixel =>
        {
            var slot = (pixel.X & 1) | ((pixel.Y & 1) << 1);
            var own = Value(pixel, slot);

            return [Value(pixel, CrossLane.QuadPermute(slot, [1, 0, 3, 2])) + own, (own & 0xff) + own + 1];
        });
    }

    // Lane index = popcount(mask & lanes below me).
    private static PixelCase LaneCount()
    {
        const string Program = """
            v_mbcnt_lo_u32_b32 v20, -1, 0
            v_mbcnt_hi_u32_b32 v21, -1, v20
            v_mbcnt_lo_u32_b32 v22, s0, 0
            v_mbcnt_lo_u32_b32 v23, exec_lo, 0
            """;

        return new PixelCase("mbcnt", Program, 4, pixel =>
        {
            var below = BitOperations.PopCount(0x5u & ((1u << pixel.Lane) - 1));

            return [pixel.Lane, pixel.Lane, below, pixel.Lane];
        })
        { Bindings = new Bindings { UserSgprs = [0x5] } };
    }

    // A run of writes under a narrowed EXEC (one branch over the lanes, Stages.ActiveRuns): the even-x lanes compute, each
    // write reading the one before it; the odd-x lanes keep every register.
    private static PixelCase ExecRunOfWrites()
    {
        const string Program = """
            v_cvt_u32_f32_e32 v10, v2
            v_mov_b32 v20, 3
            v_mov_b32 v21, 3
            v_mov_b32 v22, 3
            v_mov_b32 v23, 3
            v_and_b32_e32 v11, 1, v10
            v_cmpx_eq_u32_e32 0, v11
            v_mov_b32 v20, 1
            v_add_nc_u32_e32 v21, 1, v20
            v_mul_lo_u32 v22, v21, 3
            v_add_nc_u32_e32 v23, v22, v20
            v_add_nc_u32_e32 v20, v20, v23
            s_mov_b32 exec_lo, -1
            """;

        return new PixelCase("exec_run_of_writes", Program, 4, Expect);

        static Expected[] Expect(PixelContext pixel)
        {
            if ((pixel.X & 1) == 0)
            {
                return [8, 2, 6, 7];
            }

            return [3, 3, 3, 3];
        }
    }

    // EXEC written from an integer SGPR: only lanes whose bit is set execute.
    private static PixelCase ExecFromScalar()
    {
        const string Program = """
            v_mov_b32 v20, 0
            s_mov_b32 exec_lo, s0
            v_mov_b32 v20, 1
            s_mov_b32 exec_lo, -1
            v_mov_b32 v21, 7
            """;

        return new PixelCase("exec_from_sgpr", Program, 2, pixel => [(0x5 >> pixel.Lane) & 1, 7]) { Bindings = new Bindings { UserSgprs = [0x5] } };
    }

    // s_wqm: a lane is enabled when any lane of its quad is (the x == 0 lanes enable the x in {0, 1} quads).
    private static PixelCase WholeQuadMode()
    {
        const string Program = """
            v_cvt_u32_f32_e32 v10, v2
            v_mov_b32 v20, 0
            s_mov_b32 s12, exec_lo
            v_cmp_eq_u32_e32 vcc_lo, 0, v10
            s_and_b32 exec_lo, exec_lo, vcc_lo
            s_wqm_b32 exec_lo, exec_lo
            v_mov_b32 v20, 1
            s_mov_b32 exec_lo, s12
            """;

        return new PixelCase("wqm_exec", Program, 1, pixel => [Convert.ToUInt32(pixel.X < 2)]);
    }

    // v_readfirstlane returns the first lane with EXEC set (here the first odd-x lane of the wave).
    private static PixelCase ReadFirstLane()
    {
        const string Program = PixelValue + """

            v_and_b32_e32 v13, 1, v10
            s_mov_b32 s12, exec_lo
            v_cmp_eq_u32_e32 vcc_lo, 1, v13
            s_and_b32 exec_lo, exec_lo, vcc_lo
            v_readfirstlane_b32 s20, v12
            s_mov_b32 exec_lo, s12
            v_mov_b32 v20, s20
            """;

        return new PixelCase("readfirstlane_exec", Program, 1, pixel =>
        {
            var first = Enumerable.Range(0, pixel.WaveSize).Select(pixel.WavePixel).OfType<(int X, int Y)>().First(other => other.X % 2 == 1);

            return [Value(first)];
        });
    }

    // A v_cmp lane mask read as an integer while EXEC is partial still holds the bits of the inactive lanes.
    private static PixelCase MaskAsInteger()
    {
        const string Program = """
            v_cvt_u32_f32_e32 v10, v2
            v_and_b32_e32 v13, 1, v10
            v_mov_b32 v20, 0
            v_cmp_eq_u32_e64 s10, 0, v13
            v_cmp_eq_u32_e64 s11, 1, v13
            s_mov_b32 s12, exec_lo
            s_and_b32 exec_lo, exec_lo, s11
            v_mov_b32 v20, s10
            s_mov_b32 exec_lo, s12
            """;

        return new PixelCase("mask_as_int_partial_exec", Program, 1, pixel =>
        {
            var even = Enumerable.Range(0, pixel.WaveSize).Select(lane => pixel.WavePixel(lane)?.X % 2 == 0).ToArray();
            var mask = (pixel.X & 1) != 0 ? CrossLane.Ballot(even).Low : 0;

            return [mask];
        });
    }

    // row_shr:1 with bound_ctrl: lane l reads lane l - 1 of its 16-lane row, the row start reads 0 (on WARP only lanes
    // 0..3 of a row exist; a lane without a pixel is not compared).
    private static PixelCase RowShift()
    {
        const string Program = PixelValue + """

            v_add_nc_u32_e32 v12, 1, v12
            v_mov_b32_dpp v20, v12 row_shr:1 row_mask:0xf bank_mask:0xf bound_ctrl:0
            """;

        return new PixelCase("dpp_row_shr", Program, 1, pixel =>
        {
            var lanes = Enumerable.Range(0, pixel.WaveSize).Select(pixel.WavePixel).ToArray();
            var values = lanes.Select(other => (other?.X + (16 * other?.Y) + 1) ?? 0).Select(value => (uint)value).ToArray();
            var moved = new Dpp { RowControl = "row_shr", Shift = 1, BoundControl = true }.Move(values, old: 0);
            var source = pixel.Lane - 1;

            if ((pixel.Lane & 15) != 0 && lanes[source] is null)
            {
                return [Expected.Any];
            }

            return [Expected.Maybe(moved[pixel.Lane])];
        });
    }

    /// <summary>The lanes of a pixel's wave that hold a live pixel (of the half triangle, x + y &lt;= 6).</summary>
    private static List<int> LiveLanes(PixelContext pixel)
    {
        return [.. Enumerable.Range(0, pixel.WaveSize).Where(lane => pixel.WavePixel(lane) is not null)];
    }

    // A pixel shader starts with EXEC = live pixels only (helper lanes off), here in quads half covered by the triangle.
    private static PixelCase HelperExecInitial()
    {
        const string Program = """
            v_mbcnt_lo_u32_b32 v20, exec_lo, 0
            s_bcnt1_i32_b32 s10, exec_lo
            v_mov_b32 v21, s10
            """;

        return new PixelCase("helper_exec_initial", Program, 2, pixel =>
        {
            var live = LiveLanes(pixel);

            return [live.Count(lane => lane < pixel.Lane), live.Count];
        })
        { HalfCoverage = true };
    }

    // After s_wqm EXEC holds all 4 lanes of every quad with a live pixel (helpers included); quads are aligned lane groups.
    private static PixelCase HelperExecWholeQuad()
    {
        const string Program = """
            s_wqm_b32 exec_lo, exec_lo
            v_mbcnt_lo_u32_b32 v20, exec_lo, 0
            s_bcnt1_i32_b32 s10, exec_lo
            v_mov_b32 v21, s10
            """;

        return new PixelCase("helper_exec_wqm", Program, 2, pixel =>
        {
            var quads = LiveLanes(pixel).Select(lane => lane >> 2).Distinct().ToList();

            return [(4 * quads.Count(quad => quad < pixel.Lane >> 2)) + (pixel.Lane & 3), 4 * quads.Count];
        })
        { HalfCoverage = true };
    }
}
