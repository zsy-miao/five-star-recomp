# Wave size

How translated programs run on waves that are narrower or wider than the console's. Read this when a program gives
wrong results on a 32-lane GPU, when a mesh program is slow in its superstep form, or before changing the window
analysis (`src/FiveStar.Shaders/Translation/Waves`). The translator itself is in
[shader-translation.md](shader-translation.md).

A console program runs in waves of 32 or 64 lanes (the FSSM header says which) and names lanes by number: readlane,
writelane, permlane, DPP, ds_swizzle, ds_bpermute, lane masks, mbcnt. A PC GPU runs waves of 4 to 128 lanes, chosen by
the driver. Compute shaders can ask for a size; pixel, vertex and mesh shaders cannot in shader model 6.7.

Translated code therefore uses console (program) lane numbers through the prelude's `vw_lane`, `vw_read`,
`vw_ballot`, `vw_any` and `vw_count`; `readfirstlane` and `lane_bit` build on them. `readfirstlane` takes the first lane
with EXEC set with WaveReadLaneFirst under `if (active)` and a WaveActiveMax when the hardware wave holds no more
than the program wave (outside the group forms): WaveReadLaneAt at the ballot's lowest bit crashed AMD's compiler
(RX 7800 XT, driver 32.0.32029.2010) in CreatePipelineState on the decoration-baking mesh pipeline's pixel program,
which does it seven times in a loop, and took the process with it. A wider hardware wave (a 32-lane program in an
AMD pixel wave of 64) holds at most four program waves: the lane at the ballot's lowest bit gives its value to a
WaveActiveMax of a uint4, one component per program wave, since the same read crashed the same compiler there (a tiled
lighting pixel program, every boot after about 2 minutes); only the group forms still read it with `vw_read`. With
`TranslationOptions.EmulateWaveSize` (the default; `--native-waves` turns it off) a pixel, vertex or mesh program
that can tell (see below) starts with `#define VW_WAVE <32|64>` and `VW_EMULATE 1`, and each hardware wave of H lanes holds a window of the
program wave of W lanes:

| Hardware wave | Mapping | Result |
|---|---|---|
| H = W | the native operations | console results |
| H > W | every aligned W-lane segment is one program wave: reads add the segment's first lane, masks are cut out of the ballot, `any`, `count` and branch conditions are per segment | console results |
| H < W, pixel and vertex | the hardware wave is program lanes 0 .. H-1, a partly filled console wave; a lane at H or above is missing and reads 0, or the value the missing-lane analysis found (`vw_read_fill`) | console results when no read leaves aligned groups of H lanes, or every read that does reads a value known on a lane without a pixel |
| H < W, mesh | the hardware wave is program lanes k·H .. k·H+H-1 of the wave (64 consecutive threads, `VW_GROUP_LANES`) | reads inside the window are right; masks, counts, branch conditions and first lanes see only the window, while the console sees all 64 live threads; console results when the window analysis below finds that never matters |

The choice between paths depends only on `WaveGetLaneCount()`, which is a constant once the driver compiles the
program, so a GPU runs one path. The DXIL still holds every path: on a sample of 99 lane-indexed programs it is 14 %
larger than with `--native-waves`.

Each emulated program's first line names its floor, the narrowest hardware wave with console results:

```
// program wave 64; console results on hardware waves >= 16 lanes
```

**No emulation where nothing sees it** (`Translation/Waves/NativeWaveCheck`). The emulated operations differ from the
native ones only in lane reads by number, ballots, counts and lane numbers, and on hardware waves wider than the
program wave. A program whose wave operations are only quad operations, "any lane" as a branch (`if ([!]vw_any(m))`,
`scc = vw_any(m)` with SCC only branched on or picking a mask) and lane bits of masks that only ever hold literals, in
a 64-lane program (a 32-lane one meets AMD's 64-lane pixel waves, so only quad operations), and for mesh programs also
the window analysis below, is written without `VW_EMULATE`; its header names floor 4 and says
`// no wave emulation: ...`. Anything else (readlane, DPP rows, permlane, swizzle, bpermute, readfirstlane, ballots,
mbcnt, a shape the check does not know) keeps the emulation. On every hardware wave of at most 64 lanes the native form
computes what the emulated one does, with 22 % less DXIL on `ps_light_proxy_conservative` (401 branches). `fivestar
shader translate` prints how many programs need none.

The floor is the widest aligned lane group a cross-lane read reaches: quads 4, `row_half_mirror` and DPP8 8, DPP rows and
`v_permlane16` 16, `v_permlanex16` and `BITMASK_PERM` 32, `SWAP`/`REVERSE`/`BROADCAST` their group, `v_readlane` of a
constant lane c the next power of two above c, of a lane found in a lane mask (`s_ff1`) 1, of any other lane
(`v_readlane` from an SGPR, `ds_bpermute`, `ds_permute`) the whole wave.

**Missing lanes** (`Translation/Waves/MissingLaneAnalysis`, pixel and vertex). The lanes a narrower hardware wave lacks
are console lanes without a pixel (or vertex): EXEC clear, and in whole-wave mode (`s_or_saveexec -1`) they compute what
the program gives them. Compiled wave reductions give them the identity (`v_cndmask` with the saved EXEC: 0 for a sum
or OR, all ones for a minimum) before reading across the wave. A forward pass tracks, per class of missing lanes (lanes
H·2^k .. H·2^(k+1)-1, aligned so a group no larger stays inside), which variables hold a known value there; integer and
bool operations are computed, floats only through bit casts and selects. Below the reach, a hardware wave of H lanes
gives console results when every read that may reach lane H or above reads one known value there; that read becomes
`vw_read_fill(x, lane, value)`. A store a missing lane may make, or a read whose value differs between the waves checked,
keeps the floor. When the floor stays above 4, the second header line names why (`// narrower hardware waves differ:
...`). On the corpus this takes nearly every wave32 reduction (permlanex16, readlane 0) to floor 16 and wave64 ones
(readlane 32) to 16; floor 8 needs the exact lanes of DPP and permlane patterns, which the analysis approximates by
their aligned group.

**Part-full pixel waves** (`rdna_live_lanes.hlsli`, written into the pixel programs that read across lanes). A pixel
wave the desktop fills with fewer quads than it has lanes leaves the rest unlaunched; the console runs those lanes in
whole-wave mode with the identity of the reduction. A read of an unlaunched lane into an SGPR (`v_readlane`) takes the
reader's own value (`vw_read_live`). A read whose lane follows from the reader's (DPP, permlane, swizzle: a step of a
compiled reduction, which folds aligned blocks of lanes) takes a running lane of the block that step folds in
(`vw_read_live_fold`), since on the console an unlaunched lane carries its block's partial result: with three quads in
lanes 0-11 the quad in lanes 8-11 reaches lane 0 only through lanes 12-15. An RTX 4090 packs a draw's quads from lane
0, so 3 or 7 quads in a 32-lane wave lost one quad from the tiled-lighting minimum and maximum (the light range of
`TL_PS_*`) before this; `whole_wave_networks` shows it with `FIVESTAR_TEST_ADAPTER=hardware` (WARP's waves are one quad).

**Mesh windows** (`Translation/Waves/WindowAnalysis`). The other lanes of a mesh console wave are live threads in
other hardware waves, so a narrower hardware wave (a window) sees only its part of every mask. The analysis runs over
the translated blocks and tracks, per variable, which bits are the console's; the floor is the whole wave unless every
branch, output, store and message reads only console values. On H < W:

| Operation | Window result | Rule |
|---|---|---|
| `vw_any`/`vw_count`/`vw_ballot` result, e.g. the SCC of `s_and_saveexec` | not the console's | fine while never read (SCC is nearly always overwritten) |
| `vw_any(m)`, m = EXEC and a uniform value (`s_cselect` + `s_and vcc, exec`) | the console's when the window holds an active lane | a window known to hold one: right |
| execz / execnz / vccz / vccnz on such an m | a window without active lanes may take the other path than its console wave | fine when both paths, run with the window's lanes inactive, leave what is read where they meet as it was (below) |
| `v_readfirstlane` | first active lane of the window (some lane's value when none is active) | right in the bits equal on all lanes of the console wave when the window holds an active lane (an SGPR copy, the group's bits of the mesh thread id, a 64-bit multiply or shift of scalars: the two halves of a compound `if (active) { lo = ...; hi = ...; }` keep their value's facts as plain assignments do; with no active lane the prelude reads the window's lane 0, a lane the console never read), and in the bits equal on all active lanes when the window's active lanes are the console's and it holds one: after `exec = -1`, on the taken side of an execz branch, or for a value only written by lanes that are active then (EXEC only shrank since). A statement of another shape that is no effect (a `GetDimensions`, a load picked by a class switch, an `asuint` split of a double) gives its results the uniformity of what it reads; an effect's results (an atomic's old value, the last argument of its `Interlocked*` call) are each lane's own, and a statement reading `active` anywhere (the `v_movreld` switch, `if (active)` in each case) is guarded |
| ballot used as a mask (`lane_bit`, `s_xor exec`) | each window lane's own bit is the console's | right |
| ballot read as a number (popcount, compare with 0) | not the console's | floor = wave |

A path a window may skip or take alone is fine when: EXEC stays empty on the window's lanes (every write ands with an
empty mask, ors empty masks or restores one saved inside), every other write to those lanes is guarded by EXEC, no
SGPR, SCC, mask or unguarded VGPR it writes is live where the paths meet (a mask may be when empty on those lanes before
and after), and it has no other effect: no `s_endpgm`, store or barrier inside a block. On the path the console runs,
GS_ALLOC_REQ is fine (the window with the active lanes sends it), and so is a mesh barrier after GS_ALLOC_REQ when the
skipping window writes no output before its next barrier: without memory shared between lanes a barrier only decides
in which phase outputs are written. Programs that share LDS or memory between lanes are not analysed (floor = wave): the
windows of one console wave run unordered between barriers. The first header line names the floor; when it is the whole
wave, the second line names the first reason (`// narrower hardware waves differ: ...`).

**Supersteps** (`HlslTranslator.SuperstepVariant`, `rdna_superstep.hlsli`). For a mesh program with a floor
above 4, `fivestar shader translate` also writes `<name>.w32.hlsl`/`.dxil`, which gives console results on any hardware
wave. The blocks are cut at every wave operation: the thread deposits its value and bit in groupshared memory and
stops; when every thread of the group has stopped (at an operation, an `s_barrier` or the end), one group barrier
passes and each thread reads its console wave's result. Threads at an `s_barrier` wait until no thread is at an
operation, so the barrier holds as on the console; an LDS access is a step of its own, so the windows of one wave reach
it together. The group's console waves may be at different operations in one step, since each reads only its own
part. Every thread enters the dispatch loop each step (a stopped one through an idle case): WARP otherwise waits at
one copy of the step barrier for threads that are at another. A statement with two wave operations, or a temporary of
resource type read across a cut, gets no superstep form. Every wave operation costs a group barrier, so this form is
only for adapters whose waves are narrower than the floor. The same form serves compute programs (below) and, rewritten
by `MeshComputeFallback`, the mesh fallback.

**Compute programs** keep native wave operations and are pinned. A wave64 program whose group has at most 32 threads
is pinned to 32 lanes instead, since lanes 32..63 never exist. A wave32 program is pinned to 32 lanes as soon as it has
any wave operation, masks alone included: unpinned, AMD may run it in 64-lane waves, where lanes 32..63 read their mask
bits from the half the console has not (a TAA resolve whose loop ran until its mask was empty never ended there and the
GPU was removed). A wave64 program whose group of 33 to 64 threads uses groupshared memory is pinned to 64 lanes too:
the console runs that group as one wave, whose LDS stores and reads need no barrier, while unpinned 32-lane hardware
runs two waves that race (CS_MaterialTiles lost the other wave's class bits and the tiled lighting culled its tiles).
A wave64 program whose group holds several console waves is pinned to 64 lanes when it shares groupshared memory and
counts or ranks a wave's lanes (`vw_count`, the `v_mbcnt` rank): such a program keeps each wave's count in LDS under a
wave number it takes from the thread index (thread / 64), so on 32-lane hardware both halves of a console wave count
from lane 0 and store to one slot. `cascadeshadows_classify~CS_WriteRasterClassificationResults` so lost tiles from
its lists and left an earlier frame's entries (824 of 1,643 valid tiles in no list, 61 stale entries, in one boot); the
cascade passes never wrote those tiles and they kept the clear's shadow, the blocky bands of sunlight in the prologue
cell and yard. 11 of 2,555 compute programs take this pin (the four shadow list builders, the fire and projected-decal
vbuffer compactions, `ShallowWaterSim~CS_AssembleComputeList`, `vfx_triangleClip~CS_CollectTriangles*`); without
64-lane waves they run as their superstep form. One with no such form (both `CS_CollectTriangles`: a superstep cannot
stop inside one of their statements) stays unpinned as before, since a GPU without 64-lane waves refuses a pinned
program. Both need no other form: they keep no count under a wave number. Their list append adds the wave's count
(`s_bcnt1`) to an LDS counter from the first lane and spreads the base it returns (`readfirstlane`), each selected lane
writing at base plus its rank (`v_mbcnt`); their other LDS words are the group's triangle bitmask and counters, written
with atomics. A narrower hardware wave counts, ranks and adds for its own lanes, takes its own range and lists every
triangle once, in another order (`cs_wave_compaction_w64` on WARP's 4-lane waves).
A wave64 program left unpinned takes its lane numbers from the group index (`VW_COMPUTE_LANES`: `g_vw_lane = in_gi &
63`, ballots placed at those lanes on a narrower hardware wave), so `v_mbcnt` lane ids and lane bits are the console's
on any GPU; its counts, any-lane branches and first-lane reads stay the hardware wave's. 191 unpinned programs read
lane numbers so. For a wave64 program whose group holds more than 32 threads, the window analysis in its compute form
(`WindowAnalysis.Compute`, the mesh analysis with the 32-lane halves of a console wave as windows) decides whether
32-lane hardware waves give console results, and the header says why not (`// narrower hardware waves differ:`).
That form allows stores and atomics that read console values (a lane reading what another lane of its wave stored
without a barrier is not modelled), counts a statement guarded by EXEC in a compound (`if (active && c) { .. }`, an
atomic's guard continued on the next line) as one under `if (active)`, and rejects groupshared memory written and read
(or written and used by an atomic) with no barrier between them, which the console's one wave orders in lockstep.
A branch on "any lane" passes when its skipped path changes nothing the half reads after it (`SkipRegion`); paths
that meet only at the end (an early return) are checked to the end. Of the 592 wave64 compute programs the pin rules
leave unpinned with a wave dependence, the analysis passes 215 of the 366 with groups of one console wave (145 with
only any-lane branches) and 101 of the 226 with larger groups. Pinning the other one-wave programs to 64 lanes (151:
118 counting lanes or reading ballots) was tried and taken back: on an RTX 4090 their group-wave forms broke the
strand hair and the figure in the prologue (with either compiler; a bisection put it in the half that holds the strand-hair programs), so they stay unpinned until that form is understood.
For a program pinned to 64 lanes, which GPUs with only 32-lane waves (NVIDIA) reject, `fivestar shader translate` also writes `<name>.w32.hlsl`/`.dxil`
(`HlslTranslator.GroupWaveVariant`) when the thread group fits in one console wave: the group runs as the wave
(`VW_GROUP_WAVE`), every wave operation stores to groupshared memory, passes one barrier and reads back (lane masks
with `InterlockedOr`), so it is right on any hardware wave. A barrier needs every thread of the group, which holds
because each branch condition is itself such an operation and so is the same on every thread; a program that calls
one under a per-lane condition (`if (active)`, `&&`, `||`, `?:` before the call) gets no variant. The variant is built
from the structured form, since WARP's shader compiler crashes on barriers inside the dispatch `switch`. A program whose
group holds several console waves (they branch apart, so one barrier cannot stand in for a wave) or that calls a wave
operation under a per-lane condition gets the superstep form instead: console waves are consecutive group indices, as
on RDNA. The result's reason says `wave32 variant ok` or why there is none. A group of more than 32 threads runs as
two 32-lane hardware waves, where an LDS read can race a store of the other wave that the console's one wave ordered
in lockstep: the variant puts a group barrier before such a read (`GroupLdsBarriers`: after a plain store or a
store-like atomic not yet ordered by a barrier or wave operation, on either path of a branch or anywhere in a loop that
writes; before the lane-conditioned block a read sits in; an atomic needs one only after a plain store). A write
races the other way too: the console wave has read every lane before its next instruction overwrites a slot, while
the other hardware wave may not have read it yet (a reduction step reads its partner's slot and then writes its own),
so a plain store or an atomic after a read not yet ordered gets a barrier as well (`// LDS the other hardware wave
reads`; `cs_lds_write_after_read_w64`). Stores after stores are not ordered. shadPS4 does the same for one-wave groups
(facts only). 6 of 14 such programs in a 400-program sample get 1 to 3.

**Halves** (`Translation/Waves/HalfLanes`, after VIctory-Drumroll's rule). A wave64 compute
program that would be pinned to 64 lanes for its lane reads runs exactly in 32-lane waves instead, without a group-wave
or superstep form, when all of these hold:

| Condition | Why |
|---|---|
| every lane read stays inside an aligned group of 32 lanes (`LaneReach`: DPP rows, `ds_swizzle`, `v_permlane16`/`x16`; not `v_readlane` of lane 32 or a lane in an SGPR, `ds_bpermute`) | a half reads only itself |
| the window analysis in its compute form passes | ballots, "any lane", first lanes and LDS between barriers give the console's results in halves |
| the group holds more than 32 threads, in whole halves | each hardware wave is one half |

Such a program starts with `#define VW_HALF_LANES 1`, is pinned to 32 lanes and numbers its threads from the hardware
waves: a groupshared counter gives each wave a number in arrival order, and `in_gi = 32 * wave + WaveGetLaneIndex()`
(the thread ids follow from it), so hardware wave k is console lanes 32k .. 32k+31 in order whatever order the hardware
gives a group's threads (NVIDIA puts a 2D group's in 2x2 quads). A lane read is the hardware read of the lane within the
half (`vw_half_read`). Both helpers are written into the program, so no other program's source changes. WARP refuses
the 32-lane pin; the tests run these forms with `FIVESTAR_TEST_ADAPTER=hardware`.

In the yard scene 6 of the 145 programs pinned to 64 lanes take it: `cascadeshadows_processing~CS_ComputeMinMax`,
`depth_pyramid~CS_DepthPyramid2` and the 2- and 3-level `im~CS_Texture2DMipmap*` (`CS_Texture2DMipmap3_RGBA` took
3.2 ms a frame as its group-wave form). The 4-level mips, `CS_MinMaxDilate*`, `CS_MinMaxGenerateMipMaps` and the trail
map reductions also read lanes 32 and 36 (`v_readlane`) and stay as they were. Mesh programs in their superstep form
all wait on results across halves (the first lane's GS_ALLOC_REQ count, branches on "any lane" of the whole wave or on
VCC), so the rule changes none of them.

**Variant selection** (`FiveStar.Graphics.Programs.VariantSelector`). `fivestar shader translate` writes
`<out>/variants.json` (`ShaderManifest`): per compiled program its stage, native DXIL, console wave, floor, pinned
wave size, wave32 variant and mesh fallback, so a runtime picks the DXIL without reading HLSL. For an adapter
(`AdapterInfo`):

```mermaid
flowchart TD
  sm{"adapter has shader model 6.7?"} -->|"no"| none["incorrect"]
  sm -->|"yes"| stage{"stage"}
  stage -->|"cs"| pin{"pinned to a wave size outside<br/>WaveLaneCountMin-Max?"}
  pin -->|"no"| csok["native: ok"]
  pin -->|"yes"| gw{"wave32 variant?"}
  gw -->|"yes"| csvar["name.w32.dxil: variant"]
  gw -->|"no"| csbad["native, fails to load: incorrect"]
  stage -->|"ms"| mn{"mesh shaders and<br/>native DXIL compiled?"}
  mn -->|"no"| fb{"mesh fallback compiled?<br/>(--mesh-fallbacks)"}
  fb -->|"no"| msbad["native, fails: incorrect"]
  fb -->|"yes"| ffloor{"floor above<br/>WaveLaneCountMin?"}
  ffloor -->|"no"| fallback["fallback"]
  ffloor -->|"yes"| wide
  mn -->|"yes"| native["native"]
  stage -->|"ps, vs, gs"| native
  native --> floor{"floor above the narrowest wave?<br/>(mesh: measured mesh wave)"}
  floor -->|"no"| ok["ok"]
  floor -->|"yes"| ss{"mesh program<br/>with a superstep form?"}
  ss -->|"yes"| msvar["name.w32.dxil: variant"]
  ss -->|"no, mesh with a fallback"| wide{"adapter offers the console wave?"}
  ss -->|"no"| floorbad["incorrect"]
  wide -->|"yes"| pinned["name.msfb_cs.w64.dxil: fallback"]
  wide -->|"no"| ssfb{"superstep fallback?"}
  ssfb -->|"yes"| ssfallback["name.w32.msfb_*.dxil: fallback"]
  ssfb -->|"no"| floorbad
```

The driver picks a graphics wave anywhere between `WaveLaneCountMin` and `Max`, so a floor counts only as met when
`WaveLaneCountMin` reaches it, except for mesh shaders, whose wave is measured: at device creation
(`DesktopAdapter`, and `AdapterCatalog` for the CLI) `MeshWaveProbe` dispatches a 128-thread probe mesh shader
(`FiveStar.Graphics/Probes/mesh_wave_probe.hlsl`, embedded as source and compiled by the DXIL backend) that keeps the least `WaveGetLaneCount`, and a
mesh program whose floor that wave reaches runs its native form. An RX 7800 XT reports 32-64 but runs every mesh
shader in 64-lane waves (at 32, 64 and 128 threads and with long loops alike), so the wave64 mesh programs that took
their superstep form there (85 group-barrier stops in a skinned depth pass, 1.5 s or more per draw) run natively;
`--list-adapters` prints the measured wave. The loader logs `mesh shaders run in N-lane waves (probe)`. The fallback is a compute shader, so it can ask for the console wave: on a GPU with
64-lane waves (AMD) it runs pinned to them, natively and with console results whatever its floor.
`fivestar shader plan` prints the counts per adapter and `fivestar shader pso` creates
the form each program runs on its adapter.

Corpus (lane-indexed programs, by floor):

| Programs | 4 | 8 | 16 | 32 | 64 |
|---|---|---|---|---|---|
| ps wave32 (959) | 31 | 1 | 924 | 3 | |
| ps wave64 (906) | 368 | 41 | 482 | 4 | 11 |
| vs wave64 (1) | | | 1 | | |
| ms wave64 (115) | | | | | 115 |

All 1,982 compile (115 mesh programs, 15 of them through the fallback). Of all 8,765 mesh programs (structured
form), 6,217 now have floor 4 and 2,548 the whole wave (first reasons: a first-lane read of a per-lane value in an
output or GS_ALLOC_REQ 1,338, an integer VCC branch 588, a VCC branch whose mask lost its relation to EXEC 304, an
execz path that cannot be skipped 246); 2,511 of those get a superstep form that compiles, the other 37 compile only
through the fallback; those get a superstep fallback that compiles. Of the 203 compute programs pinned to 64 lanes, 3
have groups of at most 32 threads and are pinned to 32, and every other one gets a variant: 181 the group-wave form,
19 (groups of 36 to 512 threads) the superstep form. WARP and the RTX 4090 accept them.

What cannot be emulated:

- Pixel and vertex waves narrower than the program wave cannot read a missing lane: those stages have no groupshared
  memory and no barrier, so the value exists in no wave that could share it. Example: a wave64 reduction that ends with
  `v_readlane 32` or `63` on a 32-lane GPU.
- Mesh programs the window analysis rejects run correctly on narrower waves only in the superstep form or, without
  mesh shaders, the pinned or superstep fallback. `TranslationOptions.FastWaves` (off, set by tests only; in
  the program cache identity) trades that for speed, approximately: such a program keeps the native form when it passes
  with each hardware wave's `readfirstlane` taken for its console wave's and its branches on "any lane" of a mask or a
  ballot decided per hardware wave, and reads no lane by number (`vw_read`, `vw_count`, native wave operations, shared
  LDS). A path a hardware wave skips must still change nothing read after it, as for the exact analysis; a skip whose
  path writes scalars read after it is taken by every hardware wave instead (a jump replaces the branch), as the
  console takes it whenever another of its lanes is active. Its header says
  `// fast waves: approximate on narrower hardware waves: <why the exact analysis refused>`, and the loader logs it.
  Of the 2,540 mesh programs that need their whole console wave, 1,399 run this way (none of 049945c2, 04a7a7b5,
  LinearDepthSkin: their GS_ALLOC_REQ counts are the whole console wave's); the other 1,141 keep the superstep form.
  Parked: `MSNC_VS_CascadeShadows_drawskinnedTexture_3c28b1bd` (0194d7ba) does not finish in 5 minutes on WARP in
  this form while its superstep form does. Its branch at 0x9a8 on `vw_any(m_s_vcc)` is decided per hardware wave and
  leads to paths with different numbers of mesh barriers (one or two yields); the analysis takes the condition as the
  console's only because the facts it reads come from `readfirstlane` values fast waves approximate, so the branch is
  never checked. Refusing every barrier under a branch leaves no program fast (0 of a 127-program sample), so a fix
  needs the exact facts beside the fast ones.
- Mesh lane numbers assume `SV_GroupIndex` fills hardware lanes in order. Drivers do this; D3D12 does not promise it.

## Fewer rounds

In the superstep form every wave operation is a stop: a group barrier and a run of the dispatch switch. A program's
cost is its stops times its rounds, so the translator removes stops, and where it can, the need for the form.

| Pass | What it does | Effect measured |
|---|---|---|
| `DeadWaveOperations` | drops wave operations whose result nothing reads (a ballot into an SGPR half or an SCC write that is dead after it, by liveness over the block graph; a mesh yield keeps every register, so liveness crosses it) | stops of the 8,765 mesh programs: 1,340,858 to 406,824 |
| `BallotBits` | a lane's own bit of a ballot is read from the mask it came from, while neither is written | `CS_PedStandardSkinning`: 57 ballots to 20 |
| `SuperstepSplitter` | one round serves every ballot, `vw_any` and `vw_count` of the mask the last round took, and up to four readfirstlanes of one mask in a row | stops: 406,824 to 299,243; no program above 300 |
| Memory runs (`SuperstepSplitter.MemoryRuns`, compute) | memory steps that follow each other share the stop between them; LDS reads in a row are one step; LDS stores in a row are one step when every storing lane holds a literal address and EXEC is not written between them (below) | `cascadeshadows_classify`'s two list builders: 1,716 and 1,624 stops to 80 and 23, 2.5-2.8 and 2.8-3.1 ms a dispatch to 1.0 and 1.5 ms on an RTX 4090, every output word as before |
| `UniformWaveOperations` | a wave operation whose result every lane of the console wave already holds takes no round: `readfirstlane(x)` of a uniform value is `x`, `vw_any(m)` of a uniform mask is `m`; a branch on "any active lane" whose path changes nothing when no lane is active is always entered (never a loop's exit test or a path holding a loop) | superstep forms in every 4th mesh program: 23,912 stops to 11,663 |
| `FirstLaneExchange` | a two-phase mesh program held back by a `v_readfirstlane` under a full EXEC deposits console lane 0's value in groupshared memory, yields to the group's barrier and reads it on every thread | in every 4th mesh program 255 of 625 with a floor of 64 drop to 4, for two or three barriers |
| `WaterfallLoops` | a descriptor walked by readfirstlane, compare, run the matching lanes runs its body once with each lane's own value | 55 more programs drop to 4 |
| `AnyLaneExchange` | a branch on "any lane" of a mask becomes a groupshared maximum of every thread's bit, a yield, and a branch on the console wave's result | 278 more programs drop to 4 (9 to 42 sites each) |
| `EnteredSkips` | a skip on EXEC (s_cbranch_execz/execnz) among the any-lane sites is entered by every thread instead: no barrier. Kept when the path, run with no lane active, has no effect and writes nothing read after its join, does not lead back to the skip and holds no loop (with no lane active a loop whose exit reads lane values never ends: sgd1_0030535f reached its round bound without GS_ALLOC_REQ and drew nothing) | measured before the loop rule: the 280 programs that exchanged before, 6,762 exchanges to 2,108; 15 more drop to 4. sgd1_0030535f: 119 sites to 19 exchanged and 101 entered, with the loop rule 26 and 94 |
| Shared cases (`StructuredBodyWriter.Shared`) | in a program with any-lane exchanges, a block two phase cases reach is a case of its own, entered through `pc_hops` steps, instead of copied into each | sgd1_0030535f: DXIL 6.2 to 1.7 MB |
| Ballot halves (`ValueFact.BallotOf`) | a mask kept as ballot halves and read back by `lane_bit` keeps its facts | 58 more mesh programs drop to 4 |
| Active-lane facts (`ValueFact.ActiveExact`, `Waves.ActiveLaneFacts`) | a value written under `if (active)` from inputs the console's on the active lanes is the console's there, whatever the inactive lanes keep (a mask inside EXEC built from it is exact; a guarded export of it is the console's); forgotten when EXEC grows, not given to reads of other lanes (`vw_read`, quad operations). `(c ? a : b)` is taken apart, `lane_bit` of a ballot of a mask that is a uniform value (on the active lanes for active and U) is equal there (and a ballot of active and U loses that kind when EXEC grows; once EXEC shrank it holds lanes outside EXEC, so an EXEC read back from it has grown), and an any-lane branch whose mask becomes exact once the exchanges before it are in is exchanged too | 12 of the 23 `MS_VS_PedTransformPreSkinD` programs of the yard scene drop to 4 (their vertex mask after the meshlet record load) |

An exchange is kept only when the window analysis then passes, and its result is the console's, so no runtime check
or second body is needed. No exchange may lie in a region windows decide for themselves or after one that holds a
yield (`WindowAnalysis.Divergent`, `FirstLaneExchange.Converged`). A program that would need more than 48 any-lane
exchanges keeps its whole-wave form: the driver's compile of such a pipeline took minutes and many gigabytes.

**Memory runs.** A memory access is a step between two stops, so that the hardware waves of one console wave do it
together, after everything before it and before everything after it, as the console's one wave does in lockstep. In
a compute program accesses that follow each other need less than that, with the same results:

| Rule | Why the result is the same |
|---|---|
| a step that would begin where the last one ended is that step | two stops with nothing between them order what one orders |
| LDS reads in a row (`if (active) v = g_lds[..];`, other statements between them free of stores, atomics and wave operations) are one step | reads do not see each other, and the console wave's writes before and after them are other steps |
| LDS stores in a row are one step when each storing lane's address is a literal (the register was written with a constant under the same EXEC, `v4 = select(active, (uint)(0xc00u), v4)`) and EXEC is not written between them | every hardware wave with a lane in EXEC writes the same words in the same order, so each word ends with a value of the last store that names it, whichever wave ran last; with each store a step it ends the same way |

A run ends where EXEC or the program counter is written. A store to a computed address, an atomic and a buffer store
stay steps of their own: two lanes of the console wave may meet in one word in an order the hardware waves would not
keep. `cascadeshadows_classify`'s two list builders begin with one lane zeroing the group's LDS, about 800 stores in a
row, which was 1,600 rounds of a group of 1,024 threads in every dispatch.

The same value rewrite runs on the superstep form of compute programs and, for the values only, on the native mesh
form. Left with a floor of 64 after all of it: branches on a VCC held as an integer (461 programs), on
`!vw_any(active)` (251), first-lane effects (237), masks whose lanes are not the console's (135) and SCC (22).

**Tried and parked: any-lane exchanges for the integer VCC and SCC branches** (1 Dec 2026). Each lane deposited its
bit of a VCC held as an integer (only where every lane of every console wave is a thread), and a branch on SCC that a
mask operation of its block set from "any lane" deposited that mask. 30 of the 92 superstep mesh programs of the yard
scene then passed the window analysis. On an RTX 4090, 28 of them wrote what their superstep form writes for 2 to 11
synthetic input sets. The other two, the largest new forms (about 600 KB of DXIL: `TransformTerrainNormalTint`
e74ae427 with 14 exchanges and 17 entered skips, `PropFoliageSkinDeferred` 4352f5e1 with 12, 21 and 18 waterfall
loops), made the NVIDIA driver abort the process ("Invalid record") or refuse them (E_OUTOFMEMORY), with dxc's
validator content. In a gated boot pair with the same script the exchanged build drew the sunlit building behind
the window dark for single frames at the first prompt (5 of 200 frames; main: none) and gave no speed there
(the changed families 44.5 against 43.4 ms a frame, `PedTransformSkinAlpha` slower). The suspects are the four changed
cascade-shadow programs (`CascadeShadows_drawTexture`, `CascadeShadows_drawskinnedTexture`); not narrowed further.

## Paired lanes

The loader's `--paired-lanes` (off by default while a flicker in the gated boot is found; part of the program cache identity; `TranslationOptions.PairedLanes`)
gives a mesh program whose floor is above 32 lanes the paired form (`Waves.PairedLanes`) as its wave32 variant
instead of the superstep form. One thread runs console lanes n and n + 32 of its console wave, so a 32-lane hardware
wave is exactly one console wave: no wave operation exchanges anything between hardware waves, and nothing is carried
across stops. The idea follows ProjectLeonida/mandy's paired lanes (GPL-3.0); the code is our own.

The form is a rewrite of the program's emulated native form, which gives console results on 64-lane waves, translated
without exchanges and with every wave operation kept (`UniformWaveOperations` off, so each branch it runs once reads a
scalar or a wave operation):

- the group has half the threads; each per-lane value (vector registers, lane masks and EXEC, values made from them,
  the thread index) has a twin `_h` for the upper lane, and a statement that touches one runs for the lower lane, then
  the upper one; a scalar register is one value, the console wave's;
- control flow runs once; `vw_any`, `vw_ballot` and `readfirstlane` see both lanes of every thread of the hardware
  wave (`pr_any`, `pr_ballot`, `pr_first`), `lane_bit` reads each copy's own console lane;
- the upper lane writes a mesh output at `in_gi` inside a block where `in_gi` is its thread, so the linker's output
  trimming and the replay form (two vertices per thread) see both writes.

A program keeps the superstep form when its native form shares group memory beyond the output counts, exchanges
between waves, reads another lane by number (`vw_read`, quad operations, native wave intrinsics), returns early, calls
a wave operation under a lane's own condition or branches on a lane's own value, or when its group is not whole
console waves. The form needs 32-lane hardware waves of consecutive threads; on another width its groups end without
output. `fivestar shader replay <capture> --translator current --mesh-form paired` replays it against the superstep
form's saved outputs.
