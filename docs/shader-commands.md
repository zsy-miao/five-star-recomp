# Shader commands

The `fivestar shader` commands that translate, compile, inspect and replay programs, with the caches behind them.
Read this to run a translation by hand or to reproduce one dispatch offline; how the translator works is in
[shader-translation.md](shader-translation.md).

```
fivestar shader translate <program.fssm | folder> <out> [--cache <dir>] [--retry results.json]
                          [--stages ps,vs,cs,ms,gs] [--jobs N] [--limit N] [--step K] [--no-compile] [--dispatch]
                          [--native-waves] [--mesh-fallbacks] [--waves min-max,...] [--first-used <pipelines-used.bin>]
                          [--llvm-disassembler] [--llvm <folder>] [--dxc <path>] [--backend hlsl|dxil|dxil-only]
```

Translates every `*.fssm` (selected in name order; `--step K` takes every K-th, `--limit N` the first N; worked on
largest file first, so the few programs dxc needs minutes for do not run on alone at the end), writes
`<out>/<name>.hlsl`, compiles it to `<name>.dxil` and writes `<out>/results.json`. `--cache` keeps translations and
DXIL between runs (see Cache). `--retry` re-runs only programs whose status in that file is not final and merges the
results. `--no-compile` skips dxc. `--backend dxil` compiles every program with the DXIL backend instead of dxc, and with dxc what the backend cannot lower; `dxil-only` uses no dxc (see [dxil-backend.md](dxil-backend.md)). `--dispatch` emits the dispatch form instead of structured control flow (see Control
flow). `--native-waves` turns wave emulation off (see Wave size). A compute program pinned to 64 lanes, and a mesh program
with a floor above 4 (its superstep form), also gets `<name>.w32.hlsl`/`.dxil` where possible; its reason in
results.json says so (`wave32 variant ok`); `--mesh-fallbacks` also compiles the mesh fallback of every mesh program
that compiles (reason `fallback ok`, after `; ` when there is a superstep form), for GPUs without mesh shaders. A compiling
run ends by writing `variants.json` (see Variant selection). `--llvm-disassembler` disassembles with
llvm-mc/llvm-objdump instead of `RdnaDecoder` (see Disassembly). Every 10 seconds the command prints programs done,
elapsed time, estimated time left and finish time, and the cache counts. Every compile that runs (not one the cache
answers) appends a line to `<out>/compile-times.tsv`: source file, profile, `-O3` or `-Od`, source characters, DXIL
bytes, milliseconds and `ok`, `fail` or `timeout`. The next run into the same folder orders the programs by these times
(the others by size at the logged rate) and measures its time left in them, so the few programs that take minutes
count for what they cost.

`--waves 32-32,32-64` names the GPUs the translation is for by their hardware wave sizes; of a program with a wave
variant only the forms one of them picks are compiled (see Variant selection): a mesh program's native form only
where a GPU's narrowest wave reaches its floor, its superstep form only where one does not; a pinned compute program's
native form only where a GPU offers the pin, its wave32 variant only where one does not. A program whose native form
is left out has the note `native form not compiled`, and an older run's native DXIL of it is deleted. On an RTX 4090
(32-32) this leaves out the native form of the 2,511 mesh programs with a floor of 64, 4.2 of 36.1 hours of dxc
time. Without `--waves` every form is compiled.

`--first-used` takes the loader's pipeline journal ([d3d12x-pipelines.md](d3d12x-pipelines.md#warm-up)): the programs
it names are translated first and get their `results.json` and `variants.json`, so a game can start on them; then the
rest follows and both files are rewritten. Until then the other programs load what an earlier run left in the folder.

dxc runs as `dxc.exe -T <stage>_6_7 -E main -HV 2021 -I <out> -Fo <name>.dxil`, one process per compile, with a 180 s
limit; a timed-out compile is retried with `-Od` for 300 s (900 s with `--retry`); fallback compiles have 600 s.
Sources over 2,500,000 characters use `-Od` from the start, and so does every HLSL file whose `-O3` compile timed out
in the output folder's `compile-times.tsv` from an earlier run. dxc comes from `--dxc`, then `FIVESTAR_DXC`, then the
Windows SDK default when it exists, then `PATH`. Compiling in-process through `dxcompiler.dll` was measured no faster
(a dxc.exe start costs about 10 ms against a median compile of 0.85 s), and a process can be killed at the limit
while an in-process crash or allocation failure ends the whole run. The loader, which translates programs on first use
([d3d12x-pipelines.md](d3d12x-pipelines.md#programs-on-demand)), does compile in-process (`DxcLibraryCompiler`, same
arguments, same DXIL), since it cannot start a process per program while the game runs. The translation itself is
`CorpusTranslator.TranslateFile`, shared by both.

`results.json` is an array of `{"name", "stage", "status", "reason"}`:

| Status | Meaning |
|---|---|
| `ok` | translated and compiled |
| `ok-msfb` | mesh shader compiled through the fallback (dxc rejected the native one) |
| `skip-stage` | stage unknown or not selected |
| `regs-fail` | FSSM header not decodable |
| `disasm-fail` | disassembly failed |
| `unsupported` | an instruction or shape the translator does not handle (reason: the instruction or detail) |
| `crash` | unexpected translator error |
| `dxc-fail` | dxc rejected the HLSL (reason: its first error) |
| `dxc-timeout` | dxc did not finish (reason: instruction count) |

## Cache

`--cache <dir>` keeps work between runs, so a re-run only redoes what changed. `fivestar setup` uses
`<work folder>/shader-cache` (see [setup.md](setup.md)). Every entry is Brotli-compressed at
`<dir>/<kind>/<key[0..2]>/<key><extension>` and written through a temporary file, so an interrupted run keeps every
finished entry. Keys are SHA-256 hashes:

| Kind | Key | Entry |
|---|---|---|
| `programs/*.json` | the translator's sources (`TranslatorSources`: FiveStar.Shaders but `Dxil/` and `Cache/`, set at build; with `--llvm-disassembler` also the llvm-mc and llvm-objdump bytes), the translation options, the FSSM and container bytes | stage, status, reason, instruction count, HLSL key (programs that translated, were unsupported or crashed) |
| `hlsl/*.hlsl` | the HLSL text | the HLSL |
| `dxil/*.dxil` | dxc.exe, dxcompiler.dll and dxil.dll bytes, the fixed dxc arguments, the runtime headers, profile, `-Od`, the HLSL text | the DXIL |
| `dxil/*.error` | same | dxc's messages of a failed compile with a source diagnostic (`file:line[:column]: error:`) or `error: validation errors`; crashes and out-of-memory failures are not kept |
| `dxil/*.timeout` | same | the time limit the compile ran into; reused for limits up to that one, so `--retry` (900 s) tries again |

Programs with the same HLSL compile once, also within one run. A change to a source of FiveStar.Shaders outside
`Dxil/` (the DXIL backend) and `Cache/` (the pipeline cache readers), which no translation reaches, invalidates the
translations (all programs are translated again, about 0.1 s of one job each) but only programs whose HLSL changed are compiled again. Each run lists the entries it used in
`used/<identity>.txt`; `fivestar setup <dump> --clean-cache` removes the entries of older builds (see
[setup.md](setup.md#shader-cache)). Deleting the folder resets it.

```
fivestar shader waves <out> <fssm-folder>
```

Classifies every `ok` program of a run by wave size and dependence: wave-size agnostic, lane/EXEC bookkeeping only,
quad and first-lane operations only, or lane-indexed data movement (readlane, permlane, bpermute, DPP rows), which
breaks when a wave64 program runs on 32-lane waves or the reverse. For a run with wave emulation it also counts the
lane-indexed programs by floor (see Wave size).

```
fivestar shader pso <out> [--adapter <index | name part | warp>] [--stages ps,vs,cs,ms,gs] [--limit N] [--step K]
                    [--jobs N] [--timeout S] [--max-memory GB] [--debug-layer] [--recheck] [--dxc <path>]
fivestar shader pso --list-adapters
```

Creates a D3D12 pipeline state for every `ok` and `ok-msfb` program of `<out>/results.json` on one adapter (default:
the first hardware adapter) and records whether the runtime and driver accept it. Each program is built in the form
the adapter runs (see Variant selection): a pinned compute program the adapter cannot run as its wave32 variant
(kind `cs_w32`), a mesh program on an adapter without mesh shaders as its fallback. This finds programs dxc compiles
but a driver refuses, such as a `[WaveSize(64)]` compute program without a variant on a GPU without 64-lane waves. `--list-adapters`
prints each adapter's shader model, `WaveLaneCountMin`-`Max` (D3D12_OPTIONS1) and mesh-shader tier.

| Kind | Pipeline |
|---|---|
| `cs`, `cs_w32`, `msfb_cs` | compute |
| `vs`, `msfb_vs` | VS only; input layout from ISG1 (slot 0, 32-bit formats of the element's type and width) |
| `ps` | generated pass-through VS + PS; targets from the SV_Target outputs as RGBA32 of their type (RGBA16 for min-precision), D32_FLOAT with SV_Depth, D32_FLOAT_S8X24_UINT with SV_StencilRef |
| `gs` | generated pass-through VS + GS, topology type from the GS input primitive |
| `ms` | mesh shader only (pipeline-state stream) |

Every pipeline has no culling, no blending, depth test off and one sample. The pass-through VS (`PassThroughVertexShader`)
declares the consumer's PSV0 input elements in their order with the same types, widths, rows and interpolation
modes, so dxc packs them into the same registers; it leaves out values the rasterizer generates and adds
SV_Position for a PS that does not read it. Each one is compiled once into `<out>/pso-vs/vs_<hash>.dxil`.

**Root signature** (`BindlessRootSignature`, root signature 1.1, flags
CBV_SRV_UAV_HEAP_DIRECTLY_INDEXED | SAMPLER_HEAP_DIRECTLY_INDEXED | ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT):

| Parameter | Content |
|---|---|
| 0 | root CBV `b0` space 0: `cbuffer UserData` (128 dwords); with `--user-data-constants` 32 root constants, programs compiled with `FIVESTAR_USER_CONSTANTS` (`g_user4[8]`, s0..s31: no RDNA program is preloaded with more; reads past them are 0) |
| 1 | descriptor table, space 9: UAV `u0`-`u2`, SRV `t0` (mesh fallback) |

Everything else goes through `ResourceDescriptorHeap[]` / `SamplerDescriptorHeap[]`.

Results are appended to `<out>/pso-<adapter name>.jsonl`, one line per pipeline as soon as it is known:
`{"name", "kind", "result", "hresult", "message", "wave", "milliseconds"}`. `wave` is the size a `cs` program pins.

| Result | Meaning |
|---|---|
| `accepted` | the driver created the pipeline state |
| `rejected` | refused: the HRESULT and the exception text, or the debug layer's errors with `--debug-layer` |
| `setup-fail` | no DXIL, or the pass-through VS did not compile |
| `timeout` | no result after `--timeout` seconds (default 600) |
| `over-memory` | the process passed `--max-memory` GB of private memory (default 16); logged for the longest-running pipeline |
| `crash` | the process ended during this pipeline in two runs |

A driver compile cannot be cancelled, so the limits end the process (exit code 3): once a pipeline is past the time
limit no new one starts, and the late ones are logged when nothing else runs; above the memory limit (checked every
second) the longest-running pipeline is logged at once. Pipelines still running for another reason are retried by the
next run. Driver compiles of the largest dispatch-form programs (2-6 MB of DXIL) take minutes and up to about 50 GB
each.

A run skips pipelines already in the log, so a run after an exit resumes; `--recheck` re-creates every pipeline whose
last result is not `accepted`, and the last line of a pipeline wins. `<out>/pso-<adapter name>.started` lists each
pipeline before creation. `--jobs N` creates N pipelines at once (`--debug-layer` uses 1 so each message belongs to one
pipeline); an E_OUTOFMEMORY under several jobs can be memory pressure, so recheck those with `--recheck --jobs 1`. The
driver's implicit shader cache is turned off for the run (`ID3D12Device9::ShaderCacheControl`, needs Windows developer
mode; a warning is printed otherwise), since tens of thousands of one-off pipelines would fill its disk cache. The run
ends with the peak private memory, counts per kind and result, the pinned compute programs per wave size and the
largest error groups (numbers in messages replaced by `#`).

```
fivestar shader plan <out> [--adapter <index | name part | warp>] [--profile <name,... | all>]
```

Prints, for every adapter with a D3D12 device (or the chosen one), how many compiled programs run natively (`ok`), as
a wave32 variant, through the mesh fallback or incorrectly, and the most common reasons. It reads `variants.json` and
builds it from `results.json` when that is newer. `warp` is the software adapter (Microsoft Basic Render Driver).
`--profile` plans for GPUs not in the machine (`AdapterProfiles`, each value with its source or marked as an
assumption):

| Profile | Wave lanes | Mesh shaders |
|---|---|---|
| `ada` (NVIDIA RTX 40) | 32-32 | tier 1 |
| `rdna2` (AMD RX 6000) | 32-64 | tier 1 |
| `intel-xe2` (Lunar Lake Arc 140V, Battlemage) | 16-32 | tier 1 |
| `intel-xe-lpg` (Meteor Lake Arc, Arc A-series) | 8-32 | tier 1 |

```
fivestar shader link <out> <shaders.rpf | cache blob> [--programs <fssm folder>] [--adapter <index | name part>]
                     [--limit N] [--step K] [--jobs N] [--timeout S] [--max-memory GB] [--debug-layer] [--unlinked]
                     [--recheck]
```

Takes the distinct VS+PS and MS+PS pairs of the console pipeline cache ([pipeline-cache.md](pipeline-cache.md))
whose programs compiled in `<out>`, links each producer to its PS (see Linkage) and creates the pipeline on the
adapter: `vs+ps`, `ms+ps`, or `msfb_vs+ps` where the adapter runs the mesh fallback. A producer the link changes is
compiled once into `<out>/linked/<name>.<hash>.dxil`. `--unlinked` creates the pairs with the producers as translated,
for comparison. Results go to `<out>/link-<adapter>.jsonl` (`unlinked-<adapter>.jsonl`) with the fields, limits and
resume rules of `pso`. A cache shader that matches several programs (same code) stands for the first compiled one.

```
fivestar shader rect-gs <out> [--jobs N]
```

Compiles the rectangle-list geometry shader of every compiled vertex program of `<out>` into `<out>/rect-gs/`, one
file per distinct output signature ([vtables](d3d12x-vtables.md#rectangle-lists)).

## Dispatch replay

```
fivestar shader replay <capture> [--adapter hardware|warp|<index>] [--hlsl <file> | --translator current] [--runs N]
                       [--tolerance F] [--shown N] [--backend hlsl|dxil|dxil-only] [--dxc <path>] [--debug-layer]
                       [--group-wave] [--save-outputs <dir>] [--expected <dir>] [--game-memory video|system]
                       [--bench N] [--mesh-form native|superstep|paired] [--repeat N]
```

Runs a compute dispatch the loader captured (`--capture-dispatch`, [loader.md](loader.md)) on a fresh device: the
captured DXIL, an HLSL file (compiled as it is, with the capture's runtime headers) or the captured FSSM translated by
this build (`fivestar shader translate`'s options, after the defines the loader put before it). Each of N runs (10)
copies the inputs back, binds the bindless root as the loader does and dispatches between two timestamp queries; it
prints the DXIL size, the compile time, every run's GPU time and the median, and for each resource the program can
write whether the first run's bytes equal the captured output (bit for bit, or within `--tolerance` on dwords read as
float32; the count of differing dwords and the first `--shown` offsets). Exit code 1 when one differs, 2 when the device refuses the candidate's pipeline (a program pinned to a wave size the device lacks: nothing runs).
`--save-outputs` writes the first run's outputs as `<resource>.bin`, and `--expected` compares with such a folder
instead of the capture, so two translator builds can be checked against each other. `--group-wave` runs the
translator's wave32 variant of a wave64-pinned program, as the loader does on GPUs without 64-lane waves; `--translator current` picks that variant itself on such a device (the source line says so), since the pinned form would not load there.
Resources are in video memory; `--game-memory system` puts each captured range of game memory in memory of the
process the device imports (VirtualAlloc, OpenExistingHeapFromAddress), as the loader gives game memory to the GPU,
so the two times tell what the program pays for where game memory lives ([physical-memory.md](physical-memory.md#what-the-gpu-pays-for-system-memory)).

| Capture file | Holds |
|---|---|
| `capture.json` | pipeline, program files, user data (128 dwords; root constants or a root CBV), group counts (an ExecuteIndirect's records resolved), the view heap's size and fallback table, the resources (D3D12_RESOURCE_DESC fields, footprints per texture subresource, blobs before and after, fills and patches), the descriptors (heap index, SRV or UAV, resource, the 40 desc bytes in hex), notes |
| `blobs/<id>.in`, `.out` | a resource's bytes before and after the dispatch (a texture by its footprints) |
| `blobs/window-<offset>.bin` | the descriptor window's bytes of a table the program reads |
| `program/` | `program.dxil`, `program.fssm`, `program.hlsl`, `includes/` |

The descriptor window, an address map naming a raw view pair over each captured range of game memory at its console
address, and the reserved slots (window, map, null views, null textures) are written by the capture, so a replay sees
the heap indices and addresses the program saw. A captured view that does not fit its resource (dimension, format
outside a typeless resource's family, mips or slices past it; creating one removes the device with
DXGI_ERROR_INVALID_CALL and no debug message) is written as a null view and listed as `skipped`. Not kept: sampler descriptors (linear clamp in the replay), window
records past the tables found (a pointer the program builds itself reads null records), game memory reached only through
pointers loaded from memory, pages the address map has no view of (zeros), multisampled textures and the stencil plane.
Buffers are copied in the state the list left them in (no transition; the debug layer reports it). Other graphics draws
are not captured: they would need the pipeline's fixed-function state, the render and depth targets, vertex and index
buffers and the vertex and pixel programs linked, all of which the draw trace (`--d3d12-trace-draws`) already reads.

**Mesh draws.** `--capture-dispatch` also captures the n-th DispatchMesh or ExecuteIndirect of mesh records of a mesh
pipeline whose name holds the text: the graphics bind point's user data, the mesh program's own tables (its SGPR n is
user-data dword n - 8; not the root's tables, which the pixel program shares, nor the textures of table 0, which an
SGPR holding no table names) and the memory they reach, the root's CBV, SRV and UAV memory, the group counts, and the
pipeline's mesh half as the program (profile `ms`, its FSSM and HLSL, no DXIL). The records of an ExecuteIndirect
differ in their group counts only (the signature holds nothing else), so a group's output depends on its group id
alone: they replay as one DispatchMesh of the largest count, each as (x, 1, 1) as the loader runs them.
`--capture-dispatch-keep <address>+<bytes>,...` (hex) keeps those ranges of game memory in every capture whatever the
cap, for memory a program reaches through a pointer it builds itself (a pool range of instance records, a constant
buffer of counts). A replay runs the mesh program in a compute form (`MeshComputeFallback.ReplayRewrite`) in which each group
writes its vertex records, triangles and counts {vertices, triangles} to a slot of its own, the three buffers
`mesh-vertices`, `mesh-indices` and `mesh-counts` bound as the mesh fallback table's UAVs. The geometry is the same
words whatever order the groups ran in, so two forms of a program can be compared on the game's real inputs:

```
fivestar shader replay <capture> --translator current --save-outputs native
fivestar shader replay <capture> --translator current --mesh-form superstep --expected native
fivestar shader replay <capture> --translator current --mesh-form paired --expected native
```

The mesh outputs have no captured reference (the game's draw rasterized them): they are compared with `--expected`
only, and every replay prints what the counts say (groups, vertices, triangles). `--bench` times the compute form,
a stand-in for the mesh pipeline's own cost. The pixel stage does not run. The replay form reads its three buffers
from the descriptor heap (the fallback table's indices), so `--backend dxil-only` compiles it with the DXIL backend as
the loader compiles its programs.

`--repeat N` replays N times on fresh bindings and prints, for each run, whether its outputs equal the first run's and
the window guard's cap table as the program left it (per program: threads past the block cap, groups past the round
bound, waves past the loop cap), for a program suspected of running differently from run to run.
