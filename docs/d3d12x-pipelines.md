# D3D12.X pipeline creation

How the game creates pipeline states on the D3D12.X device and how the loader turns them into desktop
`ID3D12PipelineState` objects. Read from `game_scarlett_master.exe` (image base 0x140000000); slot numbers are device
vtable slots ([d3d12x-shim.md](d3d12x-shim.md)). Items marked *inferred* follow from how the game fills or uses a
value, not from a header. Code: `src/FiveStar.Loader/Shims/D3D12X/Pipelines`.

## The five slots

Every call passes `ID3D12PipelineState`'s IID (0x1461e06b8) and an out pointer last.

| Slot | Offset | Call site | Arguments after the device | Description |
|---|---|---|---|---|
| 55 | 0x1B8 | 0x14247a5c2 | base pipeline, u32 count, override array, IID, out | derive from a cached pipeline (below) |
| 57 | 0x1C8 | 0x142477578 | cache description (0x108 bytes), IID, out | graphics pipeline of the pipeline cache |
| 62 | 0x1F0 | 0x14247fe66 | `D3D12_COMPUTE_PIPELINE_STATE_DESC`, 0, 0, IID, out | compute pipeline; the two extra arguments are always 0 |
| 67 | 0x218 | 0x1424800d5 | cache description (0x48 bytes), IID, out | compute pipeline of the pipeline cache |
| 86 | 0x2B0 | 0x142479a87 | `D3D12_PIPELINE_STATE_STREAM_DESC`, IID, out | graphics pipeline from a stream (desktop `ID3D12Device2::CreatePipelineState`) |

Slot 101 (0x1424813ef, state-object IID) creates the ray-tracing state object and is not covered here.

```mermaid
flowchart TD
  draw["graphics pipeline wanted (0x142479760)"] --> hash["pipeline hash of shaders, formats, state"]
  hash --> lib{"pipeline cache loaded?<br/>(global 0x1475ddb90)"}
  lib -->|"yes"| lookup["look up hash (0x142479f40)"]
  lookup -->|"same fixed-function hash"| addref["AddRef the cached pipeline"]
  lookup -->|"other blend / raster / depth state"| s55["slot 55: derive with overrides"]
  lookup -->|"miss"| s86
  lib -->|"no"| s86["slot 86: build stream (0x14086f090)"]
  rs["root signature created (0x142476e20)"] --> job["job 0x1424774c0: every cached pipeline of that root signature"]
  job --> s57["slot 57"]
  cs["compute pipeline wanted (0x14247fd30)"] --> clib{"in the cache? (0x142480050)"}
  clib -->|"yes"| s67["slot 67"]
  clib -->|"no"| s62["slot 62"]
```

A graphics result is stored at +0x38 of the game's pipeline object (and bit 7 of +0x1D set), a compute result at
+0x120. Cached pipelines are kept in the cache's hash map as `pointer >> 1` and AddRef'ed on every hit.

## Creation jobs

Compute pipelines are created in deferred jobs. Loading a compute shader (0x140f9f650: bytecode read, root signature
at +0x118) takes an item from a pool of 32 (0x140f9fbd0), sets its callback 0x14247fd00 and the shader object at
+0x20 and queues it (0x1450f6bb0). The item counts in the pool counter 0x1475e8eb0.

| Function | Does |
|---|---|
| 0x14247fd00 | runs 0x14247fd30 for the shader object, then 0x140699390; returns 1 whatever the result |
| 0x14247fd30 | slot 67 when the cache has the program (0x142480050), else slot 62; on failure releases the root signature and leaves +0x120 at 0 |
| 0x140699390 | returns the item to the pool and decrements 0x1475e8eb0; at 0x80000001 it sets the event at 0x1475e8eb8 |
| 0x1458044a0 | waits until the pool is empty: adds 0x80000000 to the counter and waits for the event when jobs are left |

A task of the frame graph calls 0x1458044a0 (from 0x142499630), so the frame does not end while a creation runs. A
failed creation still completes its job, but the game later reads +0x10 to +0x2F of the pipeline at +0x120 without a
null check (0x14248c700; 0x14248c30d reads +0x10 of it): the console never fails here. Every creation slot (55, 57,
62, 67, 86) therefore answers a creation that gives no pipeline (driver failure, missing program, unreadable
description) with S_OK and a stand-in that never builds (`StandInPipelines.Unbuilt`); the failure is still counted
by cause in the sample summary, and the work recorded with it stays skipped. A failed compute pipeline in the story
mode load reached the game as null and faulted at 0x14248c30d. The cached graphics pipelines of a root signature
(0x1424774c0, slot 57) are created in jobs too.

### Stand-ins

The desktop driver compiles a translated program in seconds and the largest ones (the screen-probe and ray-traced
shadow compute programs, 5 to 10 MB of DXIL) in minutes; with a cold shader cache the frame waited for all of them.
`StandInPipelines` runs every creation of slots 55, 57, 62, 67 and 86 on the threads of a `PipelineBuildQueue` (half
the logical processors):

| Case | The game gets |
|---|---|
| done within `PipelineSlots.CreationBudget` (1 s) and no creation queued before it | the desktop pipeline or the failure |
| still running, or queued behind others | S_OK and a stand-in |

**First use.** A story load creates about 85,000 pipelines (52,000 distinct desktop ones built in the first 8
minutes of a cold boot, 32,000 more still queued), while a scene draws with few of them. So by default a pipeline the
disk cache lacks is not built at creation: the game gets a stand-in at once, and the build is queued when a command
list first sets the stand-in (SetPipelineState or a Reset with an initial pipeline). Pipelines an earlier boot used
(the journal, [Warm-up](#warm-up)) are queued at creation instead, so they are ready by the time the game draws. The sample summary counts the stand-ins deferred to first
use and how many of them were used.

A stand-in is our own `ID3D12PipelineState` (`StandInPipelineObject`): a vtable, the desktop pipeline once built
(0 before), 0x20 zero bytes the game reads, its own reference count. Its last Release releases the desktop pipeline,
or the build does when it ends later. Slot 25 of the command list (SetPipelineState) sets the built pipeline; while
it is not built the list sets nothing and drops its draws, dispatches and ExecuteIndirect calls until the next
SetPipelineState (counted in the sample summary). A derive (slot 55) from a stand-in uses the description kept
under the stand-in's address; the rectangle-list variant is made from the built pipeline. A build that fails with
E_OUTOFMEMORY is queued again 2 minutes later, twice at most (`StandInPipelines.OutOfMemoryRetries`), since the
memory was short at that moment; other failures are final. Whether a pipeline has the mesh launch stage is our own
record (`MeshLaunch.Note`), never asked of the object a list sets.

**Waiting by name.** `--wait-pipelines <part,...>` waits instead of skipping for a stand-in whose name holds one of the
parts (case-insensitive): at its first SetPipelineState the recording thread waits for the build, which the first use
made urgent, up to 60 s (`PipelineWaits`), so a frame that must be whole, such as the G-buffer of a cutscene's first
world frames, is drawn whole. The game's hang watchdog is paused meanwhile (`WatchdogPause`: the flag 0x1471b6330 the
game itself sets around long work, its earlier value put back afterwards). Past the limit the stand-in stays, its work
is skipped as without the option, and it is not waited for again; each wait is logged once per name and counted in the
sample summary (`waited for by name`). A mesh pipeline's compile can take minutes and 7 to 9 GB, so name only what the
frame needs. A stand-in is named by its programs; one waiting only for a pair's linked producer by both programs and
`(linked producer)`.

Memory while builds wait (a cold story load queues thousands):

| Item | Rule |
|---|---|
| Queued stream | keeps its subobjects and references the programs' DXIL; the native copy the driver reads is made for the cache lookup and again for the build, and freed while the stream waits in the queue (`DesktopStream.Release`) |
| DXIL | `TranslatedProgramLibrary` keeps the most recently used programs up to 1 GiB and reads older ones again; rectangle-list recipes keep program names, not DXIL. A program's DXIL is native memory (`ProgramCode`), read from its file without a managed copy and freed by the finalizer once no library, recipe or pipeline stream holds the program; a stream points at it for pipeline creation instead of copying it. As managed arrays the ~475 MB sat on the large object heap, which the GC compacts with every thread stopped |
| Build start | waits for the memory the compile is expected to take (`CompileBudget`, below) |

**Memory.** A build thread starts a build only while the machine has 8 GB of commit and 4 GB of physical memory available plus 2 GB of
each for every compile running, the new one included (`WarmMemoryGuard.RoomForBuild`, polled every 2 s).
Commit counts with the growth Windows can still give the page
files (PageFileGrowth): to the configured maximum, or three times the physical memory for a system-managed page
file, within the free space of its drive less 16 GB.

**Compile budget** (`CompileBudget`). A driver compile grows a doubling arena per pipeline (1, 2, 4, 8 GB,
[debugging.md](debugging.md#memory-map)), so several large ones admitted together take the machine to its commit
limit. A compile of 256 KB of DXIL or more therefore waits on its build thread until all of these hold; smaller ones
never wait.

| Check | Rule |
|---|---|
| Physical memory | 4 GB free plus half the game's RAM-backed growth over the last minute (at most 8 GB in all) |
| Commit | 8 GB of the system commit left now, not counting what the page file could still grow |
| Its own estimate | 2,816 bytes per byte of DXIL, 0.5 to 16 GB; on AMD adapters 4 GB per MB plus 2 GB per MB squared, at most 48 GB |
| Running compiles | their whole estimates for their first 30 s, then the process's growth since each started, between a quarter of its estimate and the whole |
| `--max-driver-compiles` | at most this many at once: by default one per 5 GB of RAM, 2 to 12 |
| `--compile-ceiling` | none starts while private bytes, the running estimates and its own would pass it (default: none) |
| More than 2 MB of DXIL | together only while their reservations stay within half of the free memory past the reserve; while the game loads, only when a command list or a game thread waits for it |
| 4 MiB of DXIL or more | a thread of its own, which also waits for 40 GB of commit |

| Case | What happens |
|---|---|
| An urgent compile (a pipeline a command list has set, or one made on a game thread) | needs only the 4 GB floor and its own estimate; while it waits no other starts, and only half the build threads take creations nobody waits for |
| Several urgent ones | the stand-in the game misses most goes first: skipped in the most frames, then the most skipped draws (`StandInUse`) |
| An estimate past the machine's physical memory | never admitted: the pipeline stays a stand-in, logged once and recorded with vendor and driver version in `unbuildable.txt` in the pipeline cache folder |
| `--host-pipelines` and more than 2 MB of DXIL | compiled first in a child process (`fivestar-loader --pipeline-host`, `PipelineHost`) that a job object holds to the free memory less the floor (at most 24 GB, 48 GB on AMD) for at most 10 minutes; past a limit it is recorded like an unbuildable one, else the loader's own create reads the pipeline from the driver's disk cache |
| No compile runs | one always may start |

Private bytes count the compile host's and leave out the loader's write-combined memory. Program work waits for the
same ceiling, so `--warm-pipelines` runs bounded too. The sample summary names the driver compiles running (pipeline,
MB of DXIL, age) and counts the queued builds and the threads waiting for memory.

### Programs on demand

The loader translates and compiles a program when a pipeline first needs it, in a compile host process, and keeps
it in the program cache: [programs-on-demand.md](programs-on-demand.md).

### Linked producers

A producer translated on its own does not always link with its pixel shader: in the opening cutscene the runtime
refused the G-buffer pipelines `PS_DeferredTextured*` + `MS_VS_Transform*` with E_INVALIDARG (debug layer error 666:
the PS reads `ATTRLO3`/`ATTRHI3`, f16 halves a mesh program with more than two params does not export), so the world
geometry they draw stayed skipped. `ProducerLinks` checks each pair's PSV0 signatures (`StageLinker.Links`: every
PS input has a producer output of the same semantic in the same register). A pair that fails gets a stand-in, and a
program worker makes the linked forms ([shader-translation.md](shader-translation.md#stages), Linkage): for a mesh
producer the PS without the inputs it never reads (`<ps>.trim.dxil`), then the producer linked to that PS
(`<producer>.link-<key>.dxil`), both in the program cache. The pipeline is then built from them. The warm-up links on its
own threads. The summary of programs on demand counts the pairs that needed a link, the links made and those that failed
(a failure is kept as `.fail` with the source and the compiler's report beside it).

### Disk cache

Built pipelines are kept in a disk cache keyed by their DXIL and state, so a later boot loads them instead of
compiling: [pipeline-disk-cache.md](pipeline-disk-cache.md).

### Warm-up

`--warm-pipelines` builds pipelines into the disk cache without the game, and the journal of the pipelines earlier
boots used decides what is built first: [pipeline-disk-cache.md](pipeline-disk-cache.md#warm-up).

## Pipeline-state stream (slot 86)

0x14086f090 zeroes 0x2B0 bytes and writes a fixed stream; the desc is `{u64 0x2B0, stream}`. Each subobject is a u32
type, then its desktop payload, pointer-aligned as with the d3d12.h stream helpers.

| Offset | Type | Payload |
|---|---|---|
| 0x000 | 0 root signature | +0x08 pointer (the pipeline's root signature, +0x80 of its shader set) |
| 0x010 | 1 VS, or 24 mesh shader | +0x18 `D3D12_SHADER_BYTECODE` |
| 0x028 | 2 PS | +0x30 |
| 0x040 | 3 DS | +0x48 |
| 0x058 | 4 HS, or 23 amplification shader | +0x60 |
| 0x070 | 5 GS | +0x78 |
| 0x088 | 8 blend | +0x8C `D3D12_BLEND_DESC` copied from the blend-state table |
| 0x1D8 | 9 sample mask | 0xFFFFFFFF |
| 0x1E0 | 10 rasterizer | +0x1E4 `D3D12_RASTERIZER_DESC` |
| 0x210 | 21 depth-stencil 1 | +0x214 `D3D12_DEPTH_STENCIL_DESC1` |
| 0x250 | 17 sample desc | count `1 << table[n]`, quality from a table |
| 0x260 | 12 input layout | +0x268 `D3D12_INPUT_LAYOUT_DESC` (elements built by 0x14086fa70) |
| 0x278 | 14 primitive topology type | |
| 0x280 | 15 render-target formats | +0x284 eight formats, +0x2A4 count (one past the last non-zero) |
| 0x2A8 | 16 depth-stencil format | |

The vertex slot gets type 24 when the shader's flags (+0x50, bits 56 and 57) mark it as a mesh shader, and the hull
slot then type 23. On the desktop 24 is the amplification and 25 the mesh shader, so the console enum is one lower
for both (*inferred*). Every other value is the desktop one.

### Shader bytecode

The bytecode of every stage comes from 0x14086f8e0 and the game's shader object:

| Shader object | Meaning |
|---|---|
| +0x08 | loaded bytecode (0 until first use) |
| +0x18 | 64-bit shader hash (the root-signature key of the cache) |
| +0x20 | stored size |
| +0x30, +0x38, +0x40 | file, reader and offset of the stored bytes |
| +0x50 | flags |

When +0x08 is empty the stored bytes are read. If they start with the u16 0xDCE7 they are an SGD5 shader record from
its constant field on (`E7 DC 0D 00`, compressed size, decompressed size at +8) and are inflated
([shader-containers.md](shader-containers.md)). The bytecode is therefore the shader's DXBC container, whose XDAT
section holds the FSSM program.

## Compute desc (slot 62)

`D3D12_COMPUTE_PIPELINE_STATE_DESC` (0x38 bytes): root signature at 0 (+0x118 of the game's compute object), CS at 8
(a DXBC container, as above), NodeMask 1 at 0x18, no cached blob, no flags. The game releases the root signature when
the call fails.

## Pipeline cache (slots 57, 67)

The `PS 00 09` blob of shaders.rpf ([pipeline-cache.md](pipeline-cache.md)) is the game's `.d3d12PipelineCache`
(string at 0x14678331a). The object at 0x1475ddb90 (constructor 0x14248d9b0) holds the magic, two 32-byte strings
and a u64; the loader (0x14248e070) accepts a file whose header equals them at 0x00, 0x04, 0x24 and 0x48, then reads
the record tables, both indexes, the metadata area and the code area (into 256-byte aligned memory).

0x14248f680 turns each graphics record into a map node keyed by the record's u64 at 0x10 (the shader hash of the
root signature), holding record 0x00..0x37 and this description:

| Offset | Size | Field |
|---|---|---|
| 0x00 | 8 | root signature (set by the caller) |
| 0x08 | 16 | fixed-function state metadata {pointer, size} |
| 0x18 | 16 | input-layout metadata {pointer, size} |
| 0x28 | 7 × 32 | per record slot: {code pointer, code size, shader-metadata pointer, shader-metadata size}; zero when empty |

Compute records become a 0x48-byte description: root signature, state metadata, the record's 0x0C metadata, then one
slot as above at 0x28.

When a root signature is created for a shader hash, a job (0x1424772f0 → 0x1424774c0) creates every cached graphics
pipeline of that hash through slot 57 and enters it in a second map by the record's u64 at 0x00 (the pipeline hash).

The lookup 0x142479f40 compares the record's 0x18 with the wanted fixed-function hash; on a mismatch it compares
0x20, 0x28 and 0x30 with the hashes of the wanted depth-stencil, rasterizer and blend state and derives (slot 55).
So 0x18 is a hash of all fixed-function state and 0x20 / 0x28 / 0x30 hash the depth-stencil, rasterizer and blend
states (*inferred* from the comparisons).

### Derive (slot 55)

The override array has 0x14C-byte entries, a u32 kind then the desc:

| Kind | Desc |
|---|---|
| 0 | `D3D12_DEPTH_STENCIL_DESC` (write mask 0 when depth is off) |
| 1 | `D3D12_RASTERIZER_DESC` |
| 2 | `D3D12_BLEND_DESC` |
| 5 | written after kind 0 when the state asks for it: 16 zero bytes, the stencil read and write masks, 0; meaning unknown |

Each desc is built from the compact state tables with desktop enum values. Entries come in the order rasterizer,
depth-stencil (then 5), blend, each only when its hash differs.

### Topology type

The stream's topology type comes from the state's topology byte (+0x1E) through a table (0x1461edaac, 4 for bytes
above 20). The table yields 0 to 4 and 19 for byte 17. The command list's topology setter (0x140032570) passes
topologies 6 and 0x13 to the D3D12 interface as triangle lists, so 19 is a triangle-class type (*inferred*: a
rectangle list) and becomes `TRIANGLE`; so does 0.

## Translation

```mermaid
flowchart LR
  desc["game description"] --> read["PipelineStreamParser / PipelineDescReader"]
  read --> gd["GraphicsPipelineDescription<br/>(desktop desc bytes, shader sources)"]
  gd --> key["ProgramKeys: 24-byte code prefix"]
  key --> lib["IProgramLibrary: translated DXIL (ahead of time or on demand)"]
  gd --> map["InputLayoutMapping: ATTR n"]
  lib --> build["DesktopPipelineBuilder: desktop stream"]
  map --> build
  build --> pso["ID3D12Device2::CreatePipelineState"]
```

| Game item | Desktop pipeline |
|---|---|
| Shader (DXBC container or cache code block) | the translated program whose code block starts with the same 24 bytes (the FSSM program inside a container and the cache's code block share them); DXIL is read from the ahead-of-time translation or the program cache, or made on demand |
| Shader stage | from the program's hardware stage: VS, PS, GS, NGG as mesh shader (no input assembler then, topology type `TRIANGLE`) |
| Root signature | `BindlessRootSignature`, created once per device; the game's root signature is kept in the description for binding translation |
| Input layout | an element becomes `ATTR` p, p the position of its semantic name and index among the non-system ISG1 inputs of the VS; elements the VS does not read become `UNUSED` k. A stream VS is its own DXBC container; a cache VS (a bare code block) takes the signature of its program's container, `<shader-dir>/../dxbc/<name>.dxbc` (`ProgramSignatures`), and only without that file element n becomes `ATTR` n |
| Blend, rasterizer, depth-stencil | passed through (stream); decoded from the context registers (cache) with 0 values replaced by the D3D12 default. Console combinations the runtime refuses are rewritten (`DesktopStateRules`): a dual-source factor on target 0 turns independent blending off and gives targets 1 to 7 the default blend; a forced sample count with depth or stencil on becomes 0; a NaN depth-bias clamp or slope scale becomes 0 (CreateRasterizerState refuses NaN; the console cache's registers hold none, game descs are not checked yet) |
| Topology type | 1 to 4 pass; 0, the console type 19 and other values become `TRIANGLE` (stream and cache) |
| Render-target and depth formats, sample mask and count (cache) | the record's 0x0C entry ([pipeline-cache.md](pipeline-cache.md#pipeline-outputs-and-vertex-input-layout)); the console's D16_UNORM_S8_UINT (118) becomes D32_FLOAT_S8X24_UINT (`DepthFormats`). Only without that entry are they guessed from the registers |
| Derive | the base pipeline's description (kept per created pipeline) with the overrides applied, created anew; the formats are the base's, which the game found by a pipeline hash over them |

`TranslatedProgramLibrary` reads DXIL from the output of `fivestar shader translate` (or from the program cache of
[programs on demand](#programs-on-demand)), finding names through a `ProgramIndex` of the extracted programs. A description that cannot be read is logged once and answered with
E_NOTIMPL; a shader without a translation with HRESULT_FROM_WIN32(ERROR_NOT_FOUND). The `--sample-threads` summary
counts failed creations by slot and cause (`no extracted program <key>`, `no loadable form of <program>`, `desktop
creation <HRESULT> (<programs>)`), names the 8 most frequent, then every key of a program not among the extracted ones
with its failures (`N for K missing programs (count x key; ...)`, or `none for missing programs`), and lists the
creations running with their age. A missing program is one the extraction did not find
([shader-containers.md](shader-containers.md)); with the executable's programs and the scan fix none was left in boot.

### Variant per adapter

When the translated folder holds `variants.json`, `ProgramVariantPicker` picks each program's file with
`VariantSelector` ([shader-translation.md](shader-translation.md#wave-size)) for the desktop device: shader model,
`WaveLaneCountMin`/`Max` (D3D12_OPTIONS1) and the mesh-shader tier (D3D12_OPTIONS7), read by `DesktopAdapter`.

| Selector result | File loaded |
|---|---|
| native | `<name>.dxil` |
| variant | `<name>.w32.dxil`: the group-wave or superstep form of a compute program pinned to a wave size outside Min-Max, or the superstep form of a mesh program whose floor is above the measured mesh wave (`WaveLaneCountMin` when unmeasured) |
| fallback (mesh program, no mesh shaders or over the output limit) | `<name>.dxil`, logged once: a pipeline takes one shader per stage, and the compute + vertex-pulling fallback needs its own draw path |
| incorrect, compute pinned without a variant | none, logged once with the adapter's wave range; creation returns ERROR_NOT_FOUND instead of a driver error |
| incorrect, other | `<name>.dxil`, logged once (results may differ from the console) |

Without `variants.json` every program loads `<name>.dxil` and a warning says so.

## Device hookup

When the device is created and the loader has `--shader-dir` and either programs on demand or `--translated-dir`,
`XboxDeviceFactory` builds the `PipelineSlots` (a `PipelineFactory` over the desktop `ID3D12Device2`,
`BindlessRoot.Create`, the `OnDemandPrograms` or a `TranslatedProgramLibrary`, the `StandInPipelines` with their build
threads and the disk cache) and `PipelineSlotHandlers.Register` binds slots 55, 57, 62, 67 and 86 through
`XboxObjects.SetHandler`. Without them the slots stay logged E_NOTIMPL stubs. Pipeline states are returned
unwrapped, so slot 55 receives the desktop pointer it registered.

## Unknown

- Whether refusals remain after the mesh topology fix (before it, about 2,000 keys per boot, mostly shadow,
  linear-depth and puddle passes; on WARP every mesh pipeline was refused, on the NVIDIA driver fewer).
- Whether the 15-block cycle without an exit edge in the ray-traced shadow programs (`*_Tiled`: from 0x11fd8 through a
  far-jump island at 0x38758 back to 0x11fd8, the jumps made with `s_getpc_b64`/`s_sub_u32`/`s_setpc_b64`) is the
  console's code or an island target off by one instruction (0x11fd4 holds the loop's `s_cbranch_execz`). The
  structurizer refuses it ("loop without exit"), so these programs translate to the dispatch-loop form (3,700 cases,
  10 MB of DXIL), which the driver compiles for minutes with tens of gigabytes.
- Whether pipelines the runtime refuses remain after linked producers ([Linked producers](#linked-producers)); the
  debug layer reported stage linkage (errors 660, 662, 666) for them.
- Override kind 5, and whether kinds 3 and 4 exist.
- The meaning of the shader flags beyond the mesh bits, and of the second stored bytecode (+0x10, size +0x2C) that
  0x14086f8e0 reads when its last argument is set (the pipeline paths pass 0).
- Whether the depth view of a D16_UNORM_S8_UINT target gets the same desktop format as the pipeline
  (D32_FLOAT_S8X24_UINT); no such target has been created yet.
- Running the mesh fallback (and linked VS forms) through pipelines, for adapters without mesh shaders.
- When the console topology type 19 is used: no pipeline in boot has it (all have type 3); topology 6 is the triangle
  fan by the hardware table (type 5).
- Which pipelines' programs read graphics user SGPRs 0 to 7 as their own; the command list fills them with SGPRs 8
  to 15 for mesh programs ([d3d12x-shim.md](d3d12x-shim.md#binding)).

## Option details

What the loader options of this page do in full; [loader.md](loader.md#running-it) lists every option in one line.

| Option | Meaning |
|---|---|
| `--program-cache <dir>`, `--no-on-demand`, `--dxc <path>`, `--shader-jobs <n>`, `--shader-backend dxil\|dxc`, `--max-driver-compiles <n>`, `--compile-ceiling <GB>` | programs translated and compiled on first use ([d3d12x-pipelines.md](#programs-on-demand)): their folder, off, the `dxcompiler.dll`, the threads, the compiler (default the DXIL backend, dxc as its fallback) |
| `--driver-background-work` | leaves the driver's background shader work on. By default the loader turns it off (ID3D12Device6::SetBackgroundProcessingMode, DISABLE_BACKGROUND_WORK, `BackgroundProcessing`): NVIDIA's driver recompiles the shaders in use in the background and keeps the results ("optional shaders") in the same tables as the first compiles, which cannot pass 512 MiB; when they cannot grow the driver removes the device inside ExecuteCommandLists (E_INVALIDARG there, DXGI_ERROR_DEVICE_REMOVED with no GPU fault and no Windows event: boots w186 to w222, at present 2500 to 3250). In w222 the optional shaders were 169 of the 524 MiB wanted at the loss and all the growth of its last two minutes; with the work off they stay at 0 (w243). Windows refuses the mode without developer mode (0x887a002d, DXGI_ERROR_SDK_COMPONENT_MISSING: issue #64's machine, where the optional shaders then reached 285 MiB): the loader warns with the code and what follows, and discards the driver's measurements every 2 s instead (the same call with the mode ALLOWED and D3D12_MEASUREMENTS_ACTION_DISCARD_PREVIOUS; it slows the recompiles at best). See [running.md](running.md#developer-mode) |
| `--no-shader-table-guard` | turns `ShaderTableGuard` off. It works on NVIDIA adapters only (PCI vendor 0x10DE; elsewhere it does and logs nothing), and on an estimate alone it only warns: pipelines are held or given up when the table was read from the driver or the background work was refused; the log line names the source. Every 64 presents it takes the size of the driver's larger shader table (both are read at every check: on `--raytracing` boots table 1 is the full one and may appear late; a line names the source at the first check and when it changes), read from the driver where its layout is known (NVIDIA 32.0.16.2124) and else estimated as 1.5 times the DXIL of the pipelines lists have set (w244: 352 MiB of table for 245 MiB of DXIL; the driver's background recompiles are not in the estimate). At 400 MiB it warns once; from 470 MiB on, pipelines no list has set yet stay stand-ins and their draws are skipped (never clears, blits, UI or lighting pipelines), until it is below 440 MiB again: missing draws instead of a removed device. From 495 MiB on (the recompiles of the pipelines in use go on where they could not be turned off) pipelines unused for a while are given up too (`PipelineEviction`), down to three quarters of the DXIL in use. Without the driver's layout and with the background work on, the estimate is doubled (issue #64: 285 of 537 MiB were recompiles) |
| `--skip-pipelines <text,...>` | pipelines whose programs' names hold one of the texts are neither built nor loaded from the cache: they stay stand-ins and their draws are skipped (logged once each), to get past one that hangs the GPU. Prologue boots hold `LinearDepthSkin,bvh_,rtdirectionalshadows,ScreenProbes_EvaluateRayRequests_RayBinning`: with `LinearDepthSkin` running, the linear-depth passes took about 820 ms of GPU a frame (w383, 462 ms per present); without it the other skinned passes (`TransformSkinD`, `PropFoliageSkin`, `PedTransformPreSkinD`, `CascadeShadows_drawskinned`) draw the characters' bodies at 263 ms per present (w384, 171 ms with them held, w382). A text ending in `@superstep` (`LinearDepthSkin@superstep`) holds only the mesh programs it names that this adapter would run in the superstep form (decided each boot from the translation; logged `held:`) and lets their native forms run: for `LinearDepthSkin` 61 of 244 programs, but the native rest still costs 50 to 110 ms of GPU a frame in the opening cutscene (`PS_LinearDepthOpaque`, w405 against w403), so the boots keep the whole family held |
