# Shader translation

`src/FiveStar.Shaders/Translation` turns a native RDNA program (FSSM, see [fssm.md](fssm.md)) into HLSL for shader
model 6.7. Public entry: `HlslTranslator.Translate(ShaderProgram) -> TranslationResult`.

## Pipeline

```mermaid
flowchart TD
  fssm["FSSM program"] --> load
  dxbc["its DXBC container, when present"] -.->|"ISG1, OSG1, PSV0"| load
  load["Load (ProgramLoader)<br/>decode the FSSM header, disassemble the code"]
  load --> blocks["Blocks (ControlFlowTranslator)<br/>rewrite long jumps, split into basic blocks,<br/>drop unreachable blocks"]
  blocks --> emit["Emitters (Translation/Emitters)<br/>one emitter per instruction family<br/>turns each instruction into HLSL statements"]
  emit --> prog["Program (Translation/Stages, Translation/Structure)<br/>structs, declarations, prologue, structured control flow<br/>or the dispatch loop, output mapping"]
  prog --> compile["Compile (CorpusTranslator, DxcCompiler)<br/>dxc, with the mesh fallback where needed or asked for"]
  cache[("TranslationCache, CachedCompiler")] -.->|"earlier results"| compile
  compile --> dxil["DXIL"]
```

The container is read from `<fssm folder>/../dxbc/<name>.dxbc` (see Disassembly and Cache).

## Disassembly

`RdnaDecoder` (`src/FiveStar.Shaders/Disassembly`) decodes RDNA 2 code in-process. The emitters parse instruction
text, so the decoder prints every instruction exactly as llvm-objdump does for gfx1013 (wave64 lane masks as with
`+wavefrontsize64`), branch targets appended as `@T0x<target>`. It also keeps the listing's quirks: a dword that is no
instruction is `.long 0x...`, a run of 8 or more zero bytes is left out, and an instruction llvm-objdump lists with an
alignment warning is dropped, as the listing parser drops that line. A VOP3 source the instruction does not read
may hold 0 or the inline constant 0 (llvm-mc 23 writes the latter, older releases the former); any other value makes the
dword `.long`. Opcode numbers and field layouts come from AMD's
"RDNA 2 Instruction Set Architecture" reference guide.

`LlvmDisassembler` (llvm-mc wraps the bytes in an object file, llvm-objdump lists it, `ObjdumpParser` reads the
listing) is the reference: `fivestar shader decode-check` compares both on every program of a folder, and
`--llvm-disassembler` makes `disasm` and `translate` use it.

```
fivestar shader decode-check <fssm-folder> [--jobs N] [--limit N] [--step K] [--llvm <folder>]
```

Prints the program, code block and instruction counts and the first difference of each mismatched program; exit code
1 when any differ. On the 25,884 programs of the dump no program differs.

## Execution model

- One HLSL invocation is one GPU lane. Every SGPR and VGPR is a `uint` variable (`s4`, `v7`, `s_vcc`, `s_m0`, `s_exec`).
- EXEC is the per-lane bool `active`. A VALU result that only calls arithmetic and conversion functions is written
  `v = select(active, (uint)(value), v)`, straight-line code (`PureExpression`); other VALU and memory results are
  written `if (active)`; stores and atomics are guarded. EXEC stays a lane mask after an integer write (`active` is
  refreshed from the bits), so saving and combining it later is bool logic, not ballots.
- A lane mask held in SGPRs (v_cmp results, saved EXEC) is a per-lane bool `m_sN`; v_cmp writes `active && cond`.
- A lane mask used as an integer (`s_bcnt1`, `s_ff1`, stored, compared) is rebuilt with `WaveActiveBallot` /
  `WaveActiveCountBits`; an integer SGPR pair used as a mask is tested with `lane_bit(lo, hi)`.
- Which form a register is in is tracked in emission order, not per path. A register that is a mask on one path and
  an integer on another (a loop's back-edge block `s_and_b64 exec, s[12:13], s[80:81]` reads the saveexec mask of the
  loop's end, while its last write in program order is an `s_buffer_load`) would be read in the wrong form, so a first
  translation finds such registers and the second keeps them in their integer variables: each mask write also sets
  them with a ballot, and mask reads test them with `lane_bit` (cases `cs_mask_on_taken_path`,
  `cs_integer_on_taken_path`). On wave64 the high dword of every mask is set this way too. The first translation
  records, per block, the form each read assumed and each write left (`MaskForms`); `MaskFormAnalysis` carries the
  forms each register may hold from block to block along the branches (registers not yet written are integers) and
  keeps only those a read may reach in the other form. A register used as an integer in one part of a program and as
  a mask in another stays a plain bool (`cs_mask_after_integer`). Before, any register ever used both ways was kept in
  its integer variables: on `CS_ScreenProbes_ActivateProbes` (wave64) that was 33 of its 34 masks; now one is (s0,
  also a `s_getpc`/`s_setpc` address), and its HLSL goes from 32,393 `vw_ballot` and 20,976 `lane_bit` to
  17,411 and 2,167.
- SCC is the bool `scc`, set by compares, logic, carries and shifts as the hardware does.
- Registers some path from the entry reads before writing are hardware inputs, assigned in a prologue (rules in
  [fssm.md](fssm.md)); a read outside the input layout is 0. The paths count, not the translation order
  (`RegisterAccesses`): a user SGPR one path overwrites keeps its value on the other, where the join reads it.

## Control flow

Every branch condition is scalar (SCC) or a wave-wide reduction (`execz`/`vccz` become `WaveActiveAnyTrue`), so all
lanes of a wave follow the same path and divergence lives only in `active`. Block leaders are the entry, branch
targets and the instruction after a branch or an early `s_endpgm`; blocks not reachable from the entry (constant tables
after the last `s_endpgm`) are skipped. A program without branches is emitted as straight-line code.

**Dispatch form** (`--dispatch`, `TranslationOptions.StructuredControlFlow` false). Blocks become `case`s of a
`switch (pc)` inside `[loop] for (uint pc_steps = 0; pc < PC_YIELD && pc_steps < ...; pc_steps++)` (see Loop guard);
each block ends by setting `pc` (`PC_END` after `s_endpgm`).

**Structured form** (the default). The blocks become nested statements:

| Graph shape | HLSL |
|---|---|
| Natural loop (back edge to a header that dominates its source) | `[loop] for (;;) { ... }`; back edge = end of body or `continue`, edge out = `break` |
| Loop with several exit targets | `uint loop_exitN` set before each `break`, tested by an if/else chain after the loop |
| Conditional branch | `if`/`else` whose arms end at the branch's immediate post-dominator |
| Arms that leave the loop on some paths | the join is the post-dominator once the edges out of the loop are set aside; the leaving arm ends in `break` |
| Arms that end the program on some paths | the join is the post-dominator once small exit tails (at most 64 lines that only lead to the end, such as a kill-and-end block) are set aside; the tails are copied into each arm |
| Arms that never join | the smaller ones inside the `if`, ending in `break`/`continue`; the largest after it |
| Early end outside every loop | `break` out of a `do { ... } while (false)` around the body |

A block reached on paths that do not join before it is copied into each path. When the copies make a scope (the top
level or one loop body) more than 1.5 times its own lines plus 256, or nesting passes 120 levels, that scope is
emitted guarded instead: `uint flowN` holds the number of the node to run, and the scope's blocks follow in
topological order, each as `if (flowN == k) { ...; flowN = <successor>; }`, so one pass runs one path; loops nested in
it stay structured. A two-phase mesh shader keeps its phase loops and `[loop] while (pc < PC_YIELD) switch (pc)`, with
one case per region (the entry and each resume point after a barrier) holding the structured code up to the next barrier
or the end; WARP's shader compiler crashes when the `while` is left out. The loop sits inside `if (pc < PC_YIELD)`:
without it dxc makes each phase one loop whose header takes a back-edge from every case and one from the barrier tail
through one latch, and NVIDIA GPUs hang on that shape (#9).

An irreducible graph (a cycle entered at more than one block) is first made reducible by entry guards
(`EntryGuards`, LLVM's FixIrreducible): each such cycle gets one header, a chain of tests on a selector
`uint irr_entryN`, and every edge into one of its entries sets the selector to that entry in a block of its own and
goes to the header. The cycle becomes one loop; the rest of the program stays structured, and the function opens with
`// control flow: N cycle(s) entered at several blocks, each given one entry guard`. The search takes the strongly
connected components of the program, guards those entered at several blocks, and searches each component again
without the edges back to its header, so cycles nested in loops are found too. 1 of 900 sampled programs needs it,
but those are large: on the RX 7800 XT, a culling compute program compiled in 8.2 s instead of 22.4 s (DXIL 245 KB
instead of 482 KB) and a raymarch one in 2.2 s instead of 7.5 s (161 KB instead of 319 KB). The same program in the
dispatch form costs the driver about three times the time of the structured form (1.7 s against 4.7 s, 3.3 s against
9.3 s) and up to seven times the memory.

The whole program keeps the dispatch form, with a comment `// control flow: dispatch loop (<reason>)`, when its graph
has a loop that never exits (`loop without exit`; DXIL requires every loop to have a break). Each thread runs the switch on its own there,
so an s_barrier inside it keeps only its memory fence (`GroupMemoryBarrier`): a thread that ended or sits in another
block never reaches the barrier the others wait in, and the group would hang (the console's s_barrier waits only for
waves that have not ended; XCL counts live waves, VIctory keeps the fence where not every lane reaches the barrier;
facts only). 4 of 400 sampled compute programs hold such a barrier; the cost is ordering across waves there.

Structured is the default since the control-flow differential (see Testing) ran both forms of real programs side by
side: their outputs are equal apart from fast-math rounding in dxc.

### Loop guard

A console program's loops end on the data the console gives it; on the PC one wrong input keeps a loop going until
the driver removes the device. So every loop is bounded (`LoopGuard`). The console has no cap: a cap is a safety net
against our own wrong inputs and must never bind for a correct program. A hit keeps the device alive, not the output
right, and is a bug to fix where the wrong input or translation comes from.

| Bound | Default | Counts |
|---|---|---|
| Loop budget, pixel, vertex, geometry, mesh | 4,096 | every iteration of every structured loop of one invocation, together |
| Loop budget, compute | 65,536 | the same; a compute thread is one of fewer and walks whole lists |
| Dispatch form | 256 blocks per allowed iteration | blocks run by the dispatch `while` |
| Superstep steps (`LoopCaps.SuperstepSteps`) | 2 blocks per allowed iteration (8,192 for mesh) | blocks a thread runs; past it the thread meets every later barrier as ended |
| Mesh group rounds (`LoopCaps.Rounds`) | 1 per allowed iteration (4,096) | barriers of the two-phase form and steps of the superstep form; every thread counts the same rounds, so all leave on the same one |

Once a budget is spent each loop leaves at its next iteration through `break` (a loop with several exits takes the
one numbered 0). A mesh program cut off at its round bound culls its primitives (`MeshDeclarations.CutEpilogue`), so
nothing it never wrote is drawn.

| Setting | Effect |
|---|---|
| `TranslationOptions.Loops` (`LoopCaps`; the loader's `--loop-caps`) | replaces the caps per stage; part of the program cache identity |
| `--loop-caps victory` | victory-gta6's caps: 4,096 compute, 256 vertex and mesh, 128 pixel, 256 mesh rounds. A diagnostic for hangs, not a default: most loops' bounds are loaded data, and low caps cut real loops (light lists, blur kernels) |
| `TranslationOptions.RoundsPerStop` (off) | bounds a superstep program's rounds at k per stop (at least 256) |

**Why these numbers.** The pixel cap keeps a correct full-screen pass far below a frame's work while a runaway draw
stops well under the driver's 2 s timeout. The mesh round bound is a time bound: a superstep round of a large mesh
program takes 40 to 60 us on an RTX 4090, so 4,096 rounds stay under a second where the earlier 65,536 ran past the
timeout. Loops exist in 4,816 of 12,067 pixel programs, 1,944 of 2,689 compute programs and 1,366 mesh programs.

**Seeing a hit.** Each hit is counted once per wave (`loop_cap_hit`, dword 3 of the program's slot in the window
guard's cap table, beside the superstep block and round caps; the dispatch form counts a wave that runs out of
blocks the same way). A program counts in the first slot from its id's low ten bits that holds its id or is free, so
two programs never share a slot or a name. The loader names the programs at each captured
present: `[window guard] present N: K programs ran into a cap`. A superstep program names its cost in its first body
line, `// superstep: <stops> stops, round bound <n>`, which the loader logs once per program: a round is a group
barrier and a run to the next stop, so many stops can outlast the driver's timeout well before the round bound.

Fewer stops mean fewer rounds; how the translator removes them is in
[shader-waves.md](shader-waves.md#fewer-rounds).

### Mesh outputs

A direct-export mesh program starts every primitive of its count as the degenerate triangle (0, 0, 0) with
SV_CullPrimitive false right after SetMeshOutputCounts, and an export culls a primitive whose indices pass the vertex
count: uninitialised or out-of-range primitives hung NVIDIA's mesh pipeline (VIctory #587). The cull starts false
because AMD's driver keeps a primitive culled once its cull was written true; a later true, such as the cut
epilogue's, is kept.

### Long jumps

| Code | Becomes |
|---|---|
| `s_getpc; s_add_u32/s_sub_u32; s_addc_u32/s_subb_u32; s_setpc` on one register pair | a static branch to the `s_getpc` address + 4 + C |
| the fetch-shader call at a vertex shader's entry | supported |
| any other `s_setpc` / `s_swappc` (indirect jump) | not supported |
| the jump's `s_getpc`, `s_add`, `s_addc` when the pair and SCC are dead at the target (`DeadJumpRegisters`) | `s_nop`: a remaining `s_getpc` makes the program read its own code, which then becomes a table in the program with a check at every `s_load` |
| a backward long jump whose C is 8 too large and lands on the `s_branch` of `s_cbranch_execz L; s_branch FAR` (three ray-traced shadow programs of the dump) | a jump to L, as every other long jump of that shape; taken literally it is a loop without exit |

## Resources

The D3D12.X layer creates the views and samplers, so it decides what descriptor memory holds. A translated program
reads the console's descriptors and turns them into heap indices or addresses:

| Descriptor | Meaning in translated code |
|---|---|
| T# dword0 | `ResourceDescriptorHeap` index, through `tex_slot` (`NullTextureSlots`): an index below `FIVESTAR_FIRST_GAME_VIEW` (21) or past the heap reads the null texture of its own dimension, never a buffer as a texture |
| T# dword3 bits 0-1 | the view's component class with typed image views: 0 float, 1 uint, 2 sint, 3 shared-exponent light (`ImageViewClasses`) |
| S# dword0 | `SamplerDescriptorHeap` index (`sampler_slot`, at most the heap's last) |
| S# built from literal constants | the static slot its words give (`StaticSampler`), listed at the top of the program; FORCE_UNNORMALIZED or FORCE_DEGAMMA refuses the program (none in the corpus) |
| S# loaded through a 32-bit pointer | read from the sampler heap's records (`SamplerPtrLoad`): pointers are relative to their own heap, each based at 0 |
| V# base (dword0, dword1 bits 0-15) | a console GPU address, looked up in the address map (`buf_view`); with base_hi 0, dword0 is a heap index (`view_slot` / `uav_slot`; past the heap: the null view) |
| V# dword1 bits 16-29, dword2, dword3 | stride; num_records; the hardware format word (gfx10 unified format in bits 12-18, destination swizzle in bits 0-11) and OOB_SELECT in bits 28-29 |
| 64-bit pointers (`s_load`, `global_*`) | high dword 0: a byte address in the window `ResourceDescriptorHeap[GPU_MEM_HEAP]` (writable view at + 1); otherwise a console GPU address in the address map (`PtrLoad`, `PtrStore`) |
| `s_getpc_b64` pointers | high dword `CODE_TAG`: loads read the program's own code, emitted as `g_code[]`; per-lane loads index only the table the pointers are moved to (`g_data[]`, `CodeData`) |
| BVH T# | dword0 = BVH base address >> 8 in the memory window ([ray-intersection.md](ray-intersection.md)) |

Every V# is read as a `ByteAddressBuffer`, whether its record came from a fixed table slot or from an index the
program computed; the shim writes raw views to match ([binding](d3d12x-binding.md#buffer-records)).

### Address map

```mermaid
flowchart LR
  addr["64-bit console<br/>address"] --> hi["high dword:<br/>4 GiB span"]
  hi --> table["span's page table"]
  table --> page["64 KiB page:<br/>heap index + offset"]
  page --> view["raw SRV over the page<br/>(its UAV follows)"]
  page -->|"unknown address"| null["null view: reads 0"]
```

The map is `ResourceDescriptorHeap[GPU_MAP_HEAP]` (slot 7; `AddressMap` writes it). Every access is looked up at its
own address, added in 64 bits, so the pages after a V#'s base need not continue its view; lanes of one wave can reach
different views, so each access's heap index is `NonUniformResourceIndex` (scalar loads too: the uniform form hung an
RX 7800 XT). The shim fills the map from its address table and from the XMem page tables, rewritten on every remap
([physical-memory.md](physical-memory.md#the-streaming-pool)).

### Range checking

Buffer accesses keep the RDNA rule: out of range, a load reads 0 and a store or atomic is dropped. Console programs
rely on it (an append writer runs past its allocation, a loop reads zeros past an end); without it those stores land
in the game memory next to the buffer. The rule follows OOB_SELECT as measured on RDNA1 and RDNA2 hardware (Leonida's
docs/buffer_bounds.md, Mesa's GFX11 column); every access is one dword and the offset is the VGPR offset plus the
instruction offset:

| OOB_SELECT | Out of range when |
|---|---|
| 0, structured | index ≥ num_records, or offset + 4 > stride |
| 1, structured | index ≥ num_records |
| 2 | num_records = 0 |
| 3, raw | offset + soffset + 4 > num_records; index × stride moves the address but is not checked |
| any | index × stride reaches 4 GiB (`buf_limit`): the hardware does not wrap, a 32-bit view offset would |

| Access | Rule |
|---|---|
| Dword loads and stores (`buffer_load/store_dword*`) | each dword checked on its own (`buf_fits`); a `dwordx2-x4` wholly in range makes one compare and one `Load2-4` / `Store2-4` (`buf_fits_all`) |
| Format accesses (`buffer_load_format`, `tbuffer_*`) | check the format's element, 1 to 16 bytes (`fmt_limit`), not a dword |
| d16 format forms | carry halves, two per VGPR: an integer format's low 16 bits, any other format as f16 |
| Atomics | one dword each; `_x2` forms and byte or short buffer accesses are refused |
| `s_buffer_load` | each dword's start against `sbuf_limit` (num_records in bytes for stride 0, else num_records × stride); OOB_SELECT ignored; a select per dword, no branch |
| soffset | counts for raw V#s only (the meshlet culling kernels address their argument slots through it) |
| Swizzled V#s (ADD_TID_ENABLE) | not modelled: the game's V#s do not set them as far as traced |

The shim's records carry the OOB_SELECT of their view's kind (raw 3, structured 0, typed and constant buffers 1).
`ComputeBufferRuleCases` has a WARP case per rule.

### Other access rules

| Case | What the translation does |
|---|---|
| A buffer the program also stores to | is loaded through its RW view (`BufLoadRW`). Which V# an access uses is told by where its registers were loaded from (`DescriptorSources`), not by the registers: compiled code reuses `s[0:3]` for several V#s |
| Wide stores in compute (`buffer_store_dwordxN`, `global_store_dwordxN`) | when the whole wave stores consecutive records into one view, the wave writes the block a dword a lane (`BufStoreN` / `PtrStoreN`): stores into system memory are fast only that way |
| Loads | use `select`, not `?:` (HLSL 2021 short-circuits `?:`, and the branches around each load cost dxc 50 to 300 %) |
| Image atomics with dmask 0x3 (0xf for cmpswap) | 64-bit `uint64_t` typed atomics on the R32G32_UINT view |
| Image loads, gathers and stores of integer views | go through a `uint4` or `int4` declaration chosen by the view's class (typed image views, the loader's default; part of the program cache identity); a d16 load of an integer view keeps the low 16 bits |
| Shared-exponent light (R9G9B9E5 bits in an R32_UINT target) | the loader points such a view at an R9G9B9E5 shadow of the texture (`SharedExponentAliases`), so the hardware decodes and filters it; class 3 decodes in the program where no shadow exists |
| `image_gather4_l` on a 2D texture or array | four `Load`s at the rounded level in gather order, coordinates clamped to the level's edge: HLSL `Gather` reads level 0 only |
| LDS byte and short accesses, `global_load_ushort` | read and write the right half |
| `s_load`, `global_load` | look every dword up at its own address, so a load across a page reaches each page |
| Cube sampling | rebuilds a direction from (s, t, face) with `cube_dir` |

## Stages

| Stage | Entry | Inputs | Outputs |
|---|---|---|---|
| PS | `Out main(PSIn pin, ...)` with the system values it uses (position, front face, sample index, coverage, barycentrics) | attrN = the input register the FSSM interpolant table names (`PixelAttributes`; the console numbers only the inputs a program reads), else the N-th non-system ISG1 register; `v_interp_mov p0` → nointerpolation; p10/p20 → `GetAttributeAtVertex` | mrtN → SV_TargetN with the OSG1 type; mrtz → SV_Depth (the conservative forms under CONSERVATIVE_Z_EXPORT); DEPTH_BEFORE_SHADER without a depth export → `[earlydepthstencil]` |
| VS | `Out main(SV_VertexID, SV_InstanceID[, FetchIn fin])` | fetch-shader attributes → `FetchIn` members `ATTR<n>` | paramN → the OSG1 register the FSSM parameter table names ([fssm.md](fssm.md#vertex-shader-block-stage-4)), else the N-th non-system register; pos0 → SV_Position; pos1.. → clip and cull distances |
| CS | `[numthreads(x, y, z)] main(SV_GroupID, SV_GroupThreadID)` | group and thread ids | none; LDS → `groupshared uint g_lds[]` |
| MS | `[numthreads(n,1,1)] [outputtopology("triangle")] main(..., out vertices, out indices, out primitives)` | group id, group index | as VS; prim export → `tris` + `SV_CullPrimitive` |
| GS | `[maxvertexcount(n)] main(<prim> GSIn gin[], SV_PrimitiveID, inout <Stream><Out>)` | ISG1 registers | through the copy shader |

### Pixel shaders

| Rule | Detail |
|---|---|
| Helper lanes | `active` starts as `!IsHelperLane()` and the entry has `[WaveOpsIncludeHelperLanes]`, so wave and quad operations see them |
| `s_wqm` of the initial EXEC straight from the entry | `active = true` (`ProgramEmitter.WholeQuadEntry`): a quad runs only with a covered pixel, and the compiler then folds the select of each vector write |
| Four or more vector writes in a row under EXEC that read no other lane | one branch `if (active) { ... }` instead of a select per write (`ActiveRuns`) |
| The final export (`done vm`) | discards lanes with EXEC clear |
| Primitive-ordered shading (POPS) | every writable view becomes `RasterizerOrdered*`; the exiting-wave-id wait passes at once |
| Packed f16 attributes | a PS reading half of an attribute channel reads `ATTRLO<n>` / `ATTRHI<n>`; a VS with up to 10 params (a mesh shader with up to 2) also exports each param unpacked into those halves |

### Linkage

D3D12 links a producer (VS, MS) and a PS by semantic and register, and registers follow declaration order. A VS
declares its params in number order, then the unpacked halves; a PS declares every non-system ISG1 register, then the
`ATTRLO`/`ATTRHI` pairs up to the highest half it reads. A pair the game compiled together then links, but a producer
translated on its own does not link with every PS it runs with:

| Why a pair fails | Cause |
|---|---|
| Two outputs share a register in the producer and sit in two in the PS | dxc never packs elements of different interpolation modes into one register, and the PS gives its inputs modes the producer lacks |
| `SV_Position` at another place | a PS declares it after its halves, a VS before |
| An input nothing exports | signature registers the producer never writes, or f16 halves of a producer with too many params |

**Pair-time linking** (`StageLinker.Link(producerHlsl, psInputs)`) rewrites the producer's `Out` struct from the
PS's PSV0 input elements: the members the PS reads come first, in the PS's order and with its modes, then the
producer's other outputs, so every input lands in the PS's register. A PS input the producer lacks is added (a
half is computed from the members of its param, anything else is 0). `fivestar shader link` applies it to the pairs
of the console pipeline cache, and the loader to every pair the runtime would refuse
([d3d12x-pipelines.md](d3d12x-pipelines.md#linked-producers)).

A mesh producer linked to a PS's full layout can pass the 32 KB a mesh shader has for the outputs of its 128
vertices. `StageLinker.TrimInputs(psHlsl)` drops the `PSIn` members the PS never reads first; the producer is then
linked to the trimmed PS, without the outputs that PS does not read. `fivestar shader link` links mesh pairs the same way.

Packed halves (`HalfPacking`):

| Item | Rule |
|---|---|
| When | the trimmed PS's inputs and the position still pass 32 KB (128 vertices x scalars x 4 B, plus the cull scalar of 128 primitives); or at translation, a PS whose inputs (one register each) and the position pass the 32 input registers (`PS_PedTextured_Eight_Decals`: nine params and the halves of thirteen) |
| Which | ped and vehicle G-buffer pairs: `MS_VS_TransformD`, `MS_VS_TransformSkinD(_NoDeform)`, `MSNC_VS_PedTransformSkinAlpha`, `MSNC_VS_PedTransformSkin_Decals` with five f16 params each |
| PS | each `ATTRLO<n>`/`ATTRHI<n>` pair becomes one `nointerpolation uint ATTRPK<n>`, the param's raw channels; each half is `f16tof32` of the three vertices' values (`GetAttributeAtVertex`) weighted by `SV_Barycentrics` (perspective-correct, as the halves were) |
| Producer | exports the param's channels as they are (`asuint`) |
| Cost | half the scalars of a packed param; a PS under the limit keeps hardware interpolation |

### Mesh shaders (NGG)

`s_sendmsg(MSG_GS_ALLOC_REQ)` (M0 = primitives << 12 | vertices) records the output counts. A primitive export holds
three 9-bit indices at bits 0, 10 and 20; bit 31 culls. Thread index code uses a virtual wave64 lane (`in_gi & 63`).

| Form | When | How |
|---|---|---|
| Two-phase | every export follows a barrier that follows the allocation | phase 1 runs without output writes until that barrier; `SetMeshOutputCounts` at top level; phase 2 resumes and writes `verts`, `tris` and `prims` directly |
| Staged | otherwise | exports are staged in compact `groupshared` structs (at most 28 KB with LDS) and copied out after the loop |
| Superstep | the program needs its whole console wave ([shader-waves.md](shader-waves.md)) | one barrier per round; the thread that sends GS_ALLOC_REQ marks it in the step's rotating buffer (`vw_ss_allocated`), which every thread reads after that step's barrier |

| Barrier rule | Reason |
|---|---|
| A thread that reached `s_endpgm` keeps meeting each phase barrier, counted out of `g_ms_live` | a console `s_barrier` waits only for waves that have not ended; a D3D12 group barrier waits for every thread |
| Phase 1 ends on GS_ALLOC_REQ's flag, read after the barrier and before a second one | read without it, threads could leave phase 1 at different rounds and the group hung |
| Phase 2 has a barrier of its own only when a block it can run yields again | NVIDIA's driver hangs the group on dxc's optimized form of a program whose phase 2 carries a barrier it never reaches |

### Geometry shaders (legacy GS)

One HLSL invocation is one lane with a private `static uint g_lds[]`.

| Item | Rule |
|---|---|
| Input vertices | written at `GS_IN_BASE` (register r component c at dword r × 4 + c, stride `GS_IN_STRIDE`); the vertex offsets in v0/v1/v3 point there |
| Ring-table load, `mbcnt` | return 0, so output records start at 0 |
| `GS_EMIT` | calls the translated copy shader as `gs_copy(record, 0)` and appends its `Out` |
| `GS_CUT` | restarts the strip |
| Record size `GS_VTX_DW` | derived from the LDS write offsets between emits |

## Limits and fallbacks

| Limit | Handling |
|---|---|
| Mesh output over 32 KB (D3D12 PC limit), or a GPU without mesh shaders | rewritten as a compute shader plus a vertex-pulling vertex shader (`MeshComputeFallback`, files `.msfb_cs.hlsl` / `.msfb_vs.hlsl`); `--mesh-fallbacks` builds it for every mesh program, and for a program with a floor above 4 also the compute shader pinned to the console wave (`.msfb_cs.w64.hlsl`) and the fallback of its superstep form (`.w32.msfb_cs.hlsl` / `.w32.msfb_vs.hlsl`) |
| HLSL over 2,500,000 characters | compiled with `-Od` (dxc's optimizer needs minutes on the largest programs) |
| Wave size | AMD lane numbers are kept. Pixel, vertex and mesh programs emulate the console wave on any hardware wave size (see Wave size). A compute program that reads other lanes by number gets `[WaveSize(32 or 64)]` (`TranslationOptions.PinWaveSize`, on in `fivestar shader translate`), so it fails to load on a GPU without that wave size instead of computing wrong results |
| f32 → f16 | `f32tof16_rne` (round to nearest even, as AMD; HLSL leaves the rounding of `f32tof16` to the implementation, and an RTX 4090's differs from round to nearest even on 52% of all f32 inputs), also for the formatted buffer accesses (a 16-bit float format's store, `enc_num`, and the d16 forms' halves, `fmt_half`). By f32 arithmetic: 2^13 times the value's binade (the half's subnormal binade at least) is added to the magnitude and taken off again in `precise` f32. That addition rounds at the half's last place, to nearest even as IEEE addition does, so what is left is exactly a half and its bits are read off; sign, infinity and NaN by selects. Equal to the integer conversion it replaced on all 2^32 inputs, compiled by dxc and by the DXIL backend, on an RTX 4090 (`HalfRoundingTests` with `FIVESTAR_TEST_ADAPTER=hardware`; a sample on WARP). `compute_graph_ops~CS_MatMulAlignedOperation` converts 208 times in its inner loop: 0.35-0.39 ms a dispatch before, 0.105-0.116 ms after |
| f16 inline constants | an f16 operation reads an inline float constant as its f16 value in the low half (1.0 is 0x3C00; before, it read the f32 constant's low half, 0). Packed operations read it the same way in the low half, the high half 0 (the compiler splats a constant with op_sel_hi 0: `v_pk_fma_f16 v1, v3, 0.5, 1.0 op_sel_hi:[1,0,0]`; before, they read the f32 pattern and 0.5 was 0; the high half is unverified on hardware) |
| 64-bit inline constants | a 64-bit operation reads an inline integer sign-extended (`v_lshlrev_b64 v[10:11], v8, 1` shifts the 64-bit 1; before, both dwords read 1) and an inline float constant's high dword as the double's (1.0 is 0x3FF00000); a 32-bit literal keeps its value in `Read` and is zero-extended by `s_mov_b64` and 64-bit compares (unverified on hardware) |
| FMA | `mad` (the prelude's exact `fma32` exists but is slow): fused on AMD and NVIDIA, unfused on WARP. `v_mad_f32`, `v_mac_f32`, `v_madak_f32` and `v_madmk_f32`, unfused on AMD, are `mad_unfused`: a `precise` product and sum, which dxc does not mark fast, so no driver contracts them (NVIDIA did) |
| `v_fract_f32` | `fract_f32`: `frac`, clamped to 0x3F7FFFFF as AMD does (`frac` of a small negative value rounds to 1.0 on NVIDIA) |

**Mesh fallback contract** (register space 9, bound through a descriptor table; not as root descriptors, since the
compute shader reads the capacities of `u0` and `u1` with GetDimensions, which root descriptors leave undefined):

| Binding | Content |
|---|---|
| CS `u0` | vertex records, `MSFB_STRIDE` bytes each (the Out struct packed in declaration order) |
| CS `u1` | uint32 triangle list |
| CS `u2` | `D3D12_DRAW_INDEXED_ARGUMENTS` + vertex counter: [0] index count, [1] instance count, [2..4] 0, [5] vertex count |
| VS `t0` | the vertex buffer of `u0`, read by `SV_VertexID` |

DispatchMesh(x, y, z) becomes: clear `u2` to {0, 1, 0, 0, 0, 0}; Dispatch(x, y, z); UAV barrier; ExecuteIndirect
DrawIndexed with arguments `u2` and index buffer `u1` (R32_UINT). A group that does not fit is dropped and its
counted index range is made degenerate; culled primitives become degenerate triangles.

The replay of a captured mesh draw (`fivestar shader replay`, [shader-commands.md](shader-commands.md#dispatch-replay))
uses the same rewrite with fixed slots (`MeshComputeFallback.ReplayRewrite`): group g = x + X (y + Y z) writes its
vertices from record g x max vertices, its triangles from index g x max triangles x 3 (group-relative indices plus that
base) and {vertices, triangles} at byte g x 8 of `u2`, the three buffers read from the descriptor heap at the fallback
table's indices instead of `space9` registers. With no atomics deciding where a group lands, two forms of a
program write the same words for the same draw, which is what a comparison on the game's inputs needs.

GPUs without mesh shaders need the fallback for every mesh program (`--mesh-fallbacks`). All 8,765 build it (structured
form). On an AMD iGPU without mesh-shader support the driver accepted every fallback pair of a 697-program sample; the
largest compute halves need up to 16.6 GB of driver memory, so sweep them with `--jobs 1`.

## Float helpers

The console's float minimum, maximum, median and legacy product are prelude helpers of several desktop operations
each. Operations are what the DXIL backend writes, bit casts not counted.

| Console operation | Helper | Kept | Operations |
|---|---|---|---|
| `v_min_f32`, `v_max_f32`, `v_min3_f32`, `v_max3_f32` (f16 too) | `min_sz`, `max_sz`, twice for three operands | -0 orders below +0; a NaN operand is skipped; a denormal reads as a zero of its sign | 7; 4 with a constant zero; 1 with another constant (folded to FMin/FMax) |
| `v_med3_f32` | `med3` | with a NaN among the three, their minimum | 11 |
| `v_mul_legacy_f32`, the legacy mad, mac and fma forms | `mul_legacy`, `mad_legacy` | a zero factor gives +0, also times an infinity or a NaN | 5; 3 with a constant factor or a square; 1 more with the add |
| the `clamp` output modifier | `saturate` | | 1 |

In the 3,522 programs of the prologue's reference scene the helpers are 24% of the statements that write a vector
register: legacy products 21% (76% of them of two values, 15% by a constant, 9% squares), minima and maxima 2.5%,
medians 0.2%. Tiled lighting, the scattering gathers, ped skinning and the cascade shadows have 18 to 30%.

Cheaper forms were measured on an RTX 4090 in November 2026 and none is used. Dispatch replay (`--bench`, back to
back, the median of five runs, each the median of 21 or 31 lists; a form's own repeat was within 0.2%):

| Program | Helpers, of the console program's vector statements | Every helper as the plain operation (wrong results) | Legacy product with one compare |
|---|---|---|---|
| `CS_AlphTransmissionPrefilterMip`, superstep form | 100 of 334 | 48.5 to 47.1 us, -3.0% | -0.2% |
| `CS_AlphaTransmissionBlurGaussianX`, group-wave form | 22 of 170 | 19.9 to 19.4 us, -2.1% | +0.6% |
| A loop of nothing but helpers (handwritten) | 13 of 20 | 29.7 to 11.3 us, -62% | +9% |

- Arithmetic alone costs what its operations count, but the programs spend their time elsewhere: taking every guard
  out, which is not an option, is worth 2 to 3%. In eleven of the frame's heaviest programs the guards are 2 to 11%
  of the DXIL instructions (17% in the sky reflection), as in these two (8 and 2%).
- The legacy product of two values, three quarters of the guards, has no cheaper exact form. `min(abs(a), abs(b)) == 0`
  in place of the two compares gives the same bits on the RTX 4090 and on WARP and is no faster.
- FMin and FMax give `min_sz`'s and `max_sz`'s bits on the RTX 4090 for every input tried (597,376 triples: 46 edge
  values in every combination, with both zeros, denormals, infinities, quiet and signalling NaNs with payloads and
  factors whose product underflows, then random bits). WARP returns its second operand for two zeros, so 1,769 of the
  same triples differ there for the minimum and 1,750 for the maximum: the zero's sign is the implementation's, and
  the helpers stay. The same holds for a median with a zero bound written as `min(max())` (equal on the RTX 4090; on
  WARP 23,622 triples differ in two of the three operand orders tried).
- Exact on any implementation: a value times itself needs no guard (`x * x` is +0 for both zeros and for denormals),
  and a median of one value and two normal constants is `min(max(x, low), high)`. Together they are at most 0.9% of
  the DXIL instructions of those heavy programs, so they are not worth retranslating every program for; a change
  that does so anyway can take them along.

The forms and the report of a gain come from foxhound (https://github.com/readmet3xt-lab/foxhound, commit 03ab739,
`crates/victory-shader/src/emit/lower.rs`; facts only), which measured 8 to 10 ms of 45 to 50 in two of four frame
replays on an RTX 4070 SUPER over its memory budget and nothing in the other two.

## Wave size

A console program runs in waves of 32 or 64 lanes and names lanes by number; a PC GPU picks its own wave size. How
translated programs keep console lane numbers, which programs need their whole wave, and the forms that give it to
them (native, pinned, superstep, any-lane exchange) are in [shader-waves.md](shader-waves.md).

## Runtime headers

`rdna_prelude.hlsli` (user SGPRs from the user-data CBV, memory and buffer access, formatted loads/stores,
cross-lane helpers, cube math, exact conversions) and `rdna_bvh.hlsli` are embedded in the assembly and written next
to the generated HLSL.

dxc inlines every helper at every call, so a helper that one instruction calls has no loops and few branches: `FmtLoad`
picks its fields from a table with `select` (after one branch, uniform as the V# is: an element of 32-bit UINT, SINT or FLOAT components in memory order, dword-aligned, is its own dwords, one dword for a one-component format instead of five), and the BVH box node handles its four children one call each. dxc unrolls
an `[unroll]` loop by rebuilding analyses of the whole function, so a few thousand inlined loops in a large program
cost tens of minutes.

## Replacing a translation

`fivestar-loader --shader-overrides <dir>` runs hand-written programs in place of translations: `<dir>/<name>.hlsl` or
`<dir>/<name>.dxil`, by the extracted program's name (`sgd1_0c5c2b06_t32_ped_skinning_cs~CS_PedStandardSkinning_0_15f19d85_Wrapped`).
`fivestar shader override-init <name> <dir> [--programs <fssm>] [--group-wave]` writes the translation (default choices;
`--group-wave` the wave32 group form) as a start, headed by the translation's hash so a later translator change shows.
The files are read once at start; the log says `[override] <name> replaced` when a pipeline first takes one.

An HLSL replacement is compiled as the translation is (DXIL backend, dxc as its fallback, or dxc alone), in this
process, behind the same mode header (`--user-data-constants`, `--evict-windows`, the window guard). Its DXIL goes to
`<program cache>/<identity>/<adapter>/<name>.override-<hash>.dxil`, the hash of the file's content, as do its `.fail`
and its linked or trimmed forms, so the translation and every edit keep their own files and pipeline-cache keys (the
pipeline key hashes the DXIL). A DXIL replacement is used as it is and cannot be linked or trimmed. Replacements need
programs made on demand.

A replacement keeps the translation's interface, since its pipeline is built with the same bindless root signature:

- the entry `main`, its `[numthreads]` and `[WaveSize]` (the adapter must run its waves, as for the translation), and its
  stage signature (for a pixel shader's producer: the same outputs, which the linker matches);
- user SGPRs read through `user_sgpr(i)` (root constants `g_user4`, or the user-data CBV), never a new root parameter;
- memory through the prelude: `sptr_views`/`SPtrLoadAt` (scalar loads from a game address), `buf_view`, `buf_offset`,
  `buf_limit`, `buf_fits`, `BufLoad`, `SBufLoad`, `BufStore`, `FmtLoad` (buffer descriptors in game memory, resolved to
  the descriptor window), `vstore_span` and the `TRACE_*` hooks (window feedback and store tracing; keep them on stores);
- `#include "rdna_prelude.hlsli"` (and `rdna_bvh.hlsli` when the translation has it); the cross-lane helpers
  (`vw_ballot`, `vw_any`, `lane_bit`, `vw_begin` in group forms) may be replaced by native wave operations where the
  program's wave is the hardware's.

## Commands

`fivestar shader translate`, `disasm`, `replay` and the other shader commands, the translation cache and the dispatch
replay are in [shader-commands.md](shader-commands.md).

## Testing

`tests/FiveStar.Shaders.Tests` takes handwritten gfx1013 programs, assembled by llvm-mc and kept in `Assembled/` as
`<name>.<key>.bin` (the key hashes the source, wave size and CPU, so a changed program is assembled again on the next
run with LLVM and its new file must be committed), decodes them with `RdnaDecoder`, translates them (structured form), compiles them with dxc and
runs them on D3D12 WARP. Results are compared with a reference model of the ISA (`Reference/`), never with the
translator's output. Covered: pixel shaders (VALU, SALU, packed f16, cross-lane, EXEC, helper lanes, control flow,
memory, formatted loads with hardware format words and swizzles, exports), compute (ids, LDS, wave32/wave64 wave
operations, buffer and global memory, atomics, a V# built from a root descriptor's address as `VS_Clear` builds it,
read and written through the address map), ray
intersection, the mesh path and its fallback (including overflow), vertex fetch, a handwritten GS, the real
VoxelizeGeneric GS programs and the executable's real `VS_Clear`, which draws from a record at a root SRV address.

Run `dotnet test tests/FiveStar.Shaders.Tests`. `FIVESTAR_LLVM` (LLVM bin folder) and `FIVESTAR_DXC` (dxc path) override
the default tool locations; the decoder comparison on real programs needs LLVM; the real-GS tests and it need `FIVESTAR_DUMP` and
`FIVESTAR_SHADER_DIR` (folder of extracted `.fssm`, containers in `../dxbc`). A test skips with the reason when a tool
or WARP is missing. `FIVESTAR_TEST_ADAPTER=hardware` runs the cases on the first hardware adapter instead of WARP;
cases whose expected values assume WARP's waves say so and fail there.
WARP runs 4-lane waves only (a pipeline with any other `[WaveSize]` fails to create), so cases
that need a full 32/64-lane wave are skipped, and `v_fma_f32` is compared fused or unfused (see FMA above). The wave emulation
is checked there with test-sized program waves of 2, 4, 16 and 64 lanes (wider, equal and narrower hardware waves), by
the mesh program, which reads lanes by console number, and by running every wave64 compute case as its group-wave
variant with full-wave expectations (including the two full-wave cases WARP otherwise skips). Mesh windows: a variant
of the mesh program whose 4-lane waves skip regions their console wave runs (an SGPR written there, `v_readfirstlane`
inside) is classified as right on 4 lanes and draws the reference; small programs check that an SGPR read after a
skipped region or a first-lane read of a per-lane value keep the whole wave as floor. Supersteps: the mesh program in
the superstep form, and a 128-thread group whose two console waves branch apart (first lane under EXEC, readlane 63, a
ballot count, a readlane only one wave runs), give console results on 4-lane waves; the mesh program also through the fallback of its superstep form, and every wave64 compute case in groups of two console waves. Missing lanes: a pixel shader with whole-wave minimum and sum reductions (permlanex16, readlane 20) is classified as right on 4 lanes and gives the quad's results there. Pair-time linking is
checked with a VS whose two float2 outputs share a register while the PS reads one of them flat: unlinked the
pipeline fails, linked it draws the flat value of the provoking vertex. Test
classes run one at a time (`xunit.runner.json`): WARP crashes the test host when they run in parallel.

**Control-flow differential** (`ControlFlowDifferentialTests`, `Differential/`). Real programs run in both forms on WARP
with the same synthetic inputs, and every output word must be equal. The harness redirects each descriptor-heap index a
program computes to a slot of the declared resource type (two per type) and each sampler index to one of eight samplers,
and fills user SGPRs, a 64 KB memory window, buffers and textures with small integers, offsets into the window and
floats in [-2, 2]. Every loop gets an iteration budget, since synthetic data can make a search or BVH walk endless.
Compute programs run as they are (one group); a pixel shader runs behind a wrapper that writes each output's raw bits
to its own uint target (16×16, each input a constant per triangle corner); a vertex shader runs in a compute wrapper
that stores the Out struct of 64 vertices; a mesh shader runs as its compute fallback (vertex records, indices, draw
arguments). Each program runs with three input sets; a form that differs from itself on a rerun is a race, not a
mismatch. `FIVESTAR_DIFF_PROGRAMS` (per stage, default 3), `FIVESTAR_DIFF_FIRST`, `FIVESTAR_DIFF_STAGE` and
`FIVESTAR_DIFF_OUT` (keeps the shaders and writes `differential.jsonl`) scale it up.

Run on 1,390 programs (the first of each stage in a fixed hash order of the names):

| Stage | Sampled | Equal | Same text | Not compared |
|---|---|---|---|---|
| Compute | 420 | 94 | 24 | 6 races; 267 large, 27 with a group barrier, 2 over the loop budget |
| Pixel | 330 | 108 | 54 | 9 WARP stalls; 155 large, 4 over the loop budget |
| Vertex | 320 | 122 | 146 | 1 fast-math difference, 2 WARP stalls; 49 large |
| Mesh | 320 | 91 | | 229 large |

"Same text": the program has no branches, so both forms are one text. Of the 415 equal programs 362 wrote at least one
output word; the others discard every pixel or skip their work on synthetic data. No difference came from the
translator:

- Fast-math (1 vertex shader): 64 words 1 ulp apart. dxc's default float optimizations (reassociation, contraction)
  treat the two code shapes differently; compiled with `-Gis` (IEEE strict) both forms agree, on WARP and on an RTX
  4090. The dispatch form is no more exact than the structured one.
- Races (6 compute programs): lanes of one console wave share LDS without a barrier. On WARP's 4-lane waves that is a
  race between waves, and each form differs from itself between runs; on an RTX 4090 both forms agree.
- WARP stalls (9 pixel, 2 vertex shaders): WARP does not finish running the dxc-optimized structured form (one compiled
  with `-Od` runs in 14 s). On an RTX 4090 both forms run in milliseconds and agree.

Not compared: dispatch-form HLSL over 64,000 characters (WARP's compiler needs minutes and many GB: 90 KB took over
10 minutes and 13 GB), compute programs with a group barrier (WARP's compiler crashes on a barrier inside the dispatch
`switch`) and geometry shaders (no harness).

## Unknown

- The fetch-shader VGPR convention beyond what the fetch table states.
- PA_CL_VS_OUT_CNTL: a misc pos export (point size, layer, viewport) is passed as a plain `POSEXP<n>` interpolant.
- Typed views: one heap slot has one view type, but integer formats and image atomics need `uint` views.
- POPS ordering beyond what rasterizer-ordered views provide.
- Which interpolation modes a producer needs when no pipeline of the cache names its PS: without a pair it is emitted
  without modes.
