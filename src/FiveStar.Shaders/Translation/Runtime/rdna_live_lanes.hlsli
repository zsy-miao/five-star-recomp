// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later
// Cross-lane reads of a pixel program that see only running lanes. A pixel wave the desktop fills with fewer pixels
// than it has lanes leaves the rest unlaunched, and a read of such a lane is undefined (it returns whatever its
// registers last held). On the console those lanes run, in whole-wave mode, with what the program gives a lane without
// a pixel: typically the identity of the reduction it computes (all ones for a minimum, 0 for a maximum or an or). A
// read of an unlaunched lane here returns the reader's own value, which a minimum, maximum, and or or leaves as it is,
// and vw_read_fill_live its known fill. VIctory reads these reductions as WaveActive operations over the running lanes
// (facts only). Written into the pixel programs that read across lanes (ProgramEmitter), not included by every
// program, so the prelude and every other program's cache keys stay as they are.
bool vw_live(uint lane) {
    uint4 live = WaveActiveBallot(true);
    return lane < 128u && ((live[lane >> 5] >> (lane & 31u)) & 1u) != 0u;
}
uint vw_read_live(uint x, uint lane) {
#if VW_GROUP_WAVE
    return vw_group_read(x, lane);
#elif VW_EMULATE
    lane &= VW_WAVE - 1u;
    if (!VW_GROUP_LANES && WaveGetLaneCount() == VW_WAVE) return vw_live(lane) ? WaveReadLaneAt(x, lane) : x;
    uint hw = vw_origin() + lane, count = WaveGetLaneCount();
    uint v = WaveReadLaneAt(x, min(hw, count - 1u));
    return hw >= count ? 0u : vw_live(hw) ? v : x;
#else
    return vw_live(lane) ? WaveReadLaneAt(x, lane) : x;
#endif
}
uint vw_read_fill_live(uint x, uint lane, uint fill) {
#if VW_EMULATE && !VW_GROUP_LANES
    lane &= VW_WAVE - 1u;
    uint hw = vw_origin() + lane, count = WaveGetLaneCount();
    uint v = WaveReadLaneAt(x, min(hw, count - 1u));
    return hw < count && vw_live(hw) ? v : fill;
#else
    return vw_read_live(x, lane);
#endif
}
// A read whose lane follows from the reader's (DPP, permlane, swizzle) in a pixel program. A compiled wave reduction
// folds aligned blocks of lanes step by step (pairs, quads, eights, rows, the two rows): each lane takes the value of a
// lane of the other half, so a partial result travels through fixed lanes. On the console a lane without a pixel
// carries it like any other; an unlaunched lane carries nothing, and its reader's own value drops what it should have
// brought (three quads in lanes 0-11: the quad in lanes 8-11 reaches lane 0 only through lanes 12-15). The lane to take
// for hardware lane hw: hw when it runs; else a running lane of the block that step folds in, the aligned block of hw
// below the highest bit in which hw differs from the reader's lane, whose lanes all hold that block's partial result;
// 0xffffffff when no lane of it runs (it holds what a lane without a pixel holds).
uint vw_fold_lane(uint hw) {
    uint4 live = WaveActiveBallot(true);
    uint word = live[(hw >> 5) & 3u];
    uint d = WaveGetLaneIndex() ^ hw;
    uint b = d == 0u ? 1u : 1u << min((uint)firstbithigh(d), 5u);
    uint block = word & ((b >= 32u ? 0xffffffffu : (1u << b) - 1u) << (hw & 31u & ~(b - 1u)));
    if (((word >> (hw & 31u)) & 1u) != 0u) return hw;
    return block != 0u ? (hw & ~31u) + firstbitlow(block) : 0xffffffffu;
}
uint vw_read_live_fold(uint x, uint lane) {
#if VW_EMULATE
    lane &= VW_WAVE - 1u;
    uint hw = vw_origin() + lane, count = WaveGetLaneCount();
    uint from = vw_fold_lane(min(hw, count - 1u));
    uint v = WaveReadLaneAt(x, from == 0xffffffffu ? WaveGetLaneIndex() : from);
    return hw >= count ? 0u : v;
#else
    uint from = vw_fold_lane(lane);
    return WaveReadLaneAt(x, from == 0xffffffffu ? WaveGetLaneIndex() : from);
#endif
}
uint vw_read_fill_live_fold(uint x, uint lane, uint fill) {
#if VW_EMULATE
    lane &= VW_WAVE - 1u;
    uint hw = vw_origin() + lane, count = WaveGetLaneCount();
    uint from = vw_fold_lane(min(hw, count - 1u));
    uint v = WaveReadLaneAt(x, from == 0xffffffffu ? WaveGetLaneIndex() : from);
    return hw < count && from != 0xffffffffu ? v : fill;
#else
    return vw_read_live_fold(x, lane);
#endif
}
