# D3D12.X indirect execution

How the game's ExecuteIndirects (list slot 61) run. The console validates nothing; on the desktop a record left with
garbage by a skipped or mistranslated producer (a dispatch of 0xFFFFFFFF groups) runs until the driver resets the
device. So by default records are copied and clamped before they run, and only proven pipelines run on the game's
own records. Code: `src/FiveStar.Loader/Shims/D3D12X` (`IndirectClamp`, `IndirectGather`, `IndirectBatch`,
`IndirectDirect`). Overview: [D3D12.X shim](d3d12x-shim.md).

```mermaid
flowchart TD
  ei["ExecuteIndirect<br/>list slot 61"] --> direct{"named mesh pipeline<br/>and nothing skipped?"}
  direct -->|"yes"| own["run on the game's records"]
  direct -->|"no"| gather{"--indirect-gather:<br/>nothing earlier wrote them?"}
  gather -->|"yes"| prelude["prelude list<br/>clamps before the segment"]
  gather -->|"no"| batch{"--indirect-batch"}
  batch -->|"yes"| job["joins the open clamp batch"]
  batch -->|"no"| clamp["clamp pass of its own"]
  prelude --> run["execute the clamped copy"]
  job --> run
  clamp --> run
```

## Command signatures

The game makes five (0x1424794da), each with one argument; the X-only type 0x69 becomes DISPATCH at creation and its
argument dword after the type is written as 0.

| Signature | Stride | Used by |
|---|---|---|
| DRAW | 16 | |
| DRAW_INDEXED | 20 | |
| 0x69 (X dispatch) | 12 | 0x14248cd20 (list at context +0x12348), 0x140094421 |
| DISPATCH | 12 | 0x14248cbe0 (list at +0x127C8) |
| DISPATCH_MESH | 12 | the mesh draw 0x14325B4F0, inside a draw-list walk |

## Clamp

A compute program of ours (HLSL, compiled once by d3dcompiler_47) copies the records into the list's scratch buffer,
clamps them, and the list executes the copy. The game's buffers are not touched; the list's compute root signature
and pipeline are set again afterwards.

| Bound | Value |
|---|---|
| Draw | 2^24 vertices, 2^26 vertex instances |
| Dispatch | 65,535 groups a dimension, 2^20 a dispatch (more runs nothing) |
| Mesh | the console's mesh dispatch is one-dimensional: it reads a record's first count only, and the title leaves the other two as its memory held them (0 as well: (1593, 0, 0) is a filled record). x groups run as (x, 1, 1); a first count over 65,535 runs empty (an unfilled record). Until 30 Nov the other two ran as min(y, 1) and min(z, 1), so a record with a 0 there ran no group at all |
| Records past a count buffer's count | copied unclamped, never run |
| Work budget per recording | 2^27 work items (a vertex instance 1, a compute group 64, a mesh group 128), after victory-gta6: a record that does not fit runs empty and charges nothing; a counter in the scratch, charged by compare-exchange |

**Barriers on the scratch.** By default enhanced buffer barriers where the device has them (D3D12_OPTIONS12,
`ClampBarriers`): one before a recording's first clamp, one per clamp from its writes to the argument fetch (or the
amplification stage's read under `--mesh-launch`). Each later SyncBefore holds the scopes earlier ones ended in. A
compute list's barriers name no VERTEX_SHADING: the runtime refuses it at Close. The legacy form takes three
transitions per execution, the first of which waits for the previous indirect execution, so a list's indirect draws
never overlap. The clamp's first use logs which form runs.

## Gather and batch

| Mode | Rule |
|---|---|
| Gather (`--indirect-gather`) | an ExecuteIndirect without a count buffer (up to 64 records) whose records nothing earlier in its list segment can have written takes slots in the list's gather buffer. Before the segment runs, a prelude list on the same queue clamps them in passes of up to 26 records per source buffer, with a budget of its own per segment. After victory-fork's gather (facts only) |
| What ends gathering | the first barrier or cache flush after work that may write memory (a dispatch, a copy, a memory write, a draw or ExecuteIndirect of a pipeline whose programs store; an undecoded pipeline counts as storing); a memory wait ends it at once |
| Batch (`--indirect-batch`, sets gather) | an ExecuteIndirect not gathered joins the list's open batch: the first after a point where arguments may change opens it (one pass over a 255-record job table in the user-data ring, then one barrier into the argument fetch); later ones execute from their slots in the batch's 8 KiB scratch piece. It ends where gathering ends, at a new segment or recording; a full table or piece, or a fifth source buffer, opens a new one. Count buffers join (records past the count zeroed). After the 7900 XTX fork of VIctory (facts only) |
| Mesh launch (`--mesh-launch`) | one mesh record without a count buffer becomes DispatchMesh(1, 1, 1) of an amplification stage of ours that reads the record where the game wrote it, bounds and charges it and launches the groups. Mesh programs then declare a 4-byte payload (`TranslationOptions.MeshPayload`, part of the cache identity). After Kelvaroq's patch 0041 |

The `[indirect gather]` and `[indirect batch]` sample lines count gathered, batched and alone ExecuteIndirects, the
alone ones by why (`IndirectGatherMiss`), and passes by why each opened (`IndirectBatchOpen`).

## Direct records

`IndirectDirect`: a mesh ExecuteIndirect without a count buffer whose pipeline name holds one of `--direct-indirect`'s
texts (default `PS_Deferred,PS_TexturedDeferred,CascadeShadows`, the G-buffer and cascade shadows) runs on the game's
own records, unclamped. It falls back to the clamp for 2 presents after any draw or dispatch was skipped for a
pipeline still being built, and while a dispatch of its own recording was. Passes held by `--skip-pipelines` do not
count.

A direct record reaches the desktop with the three counts the game left, and the desktop multiplies them where the
console reads the first only: (x, 0, 0) would draw nothing and (x, 2, 1) twice. In the opening cutscene every mesh
record with a first count above 0 holds (x, 1, 1), on every path (see Measured), so the direct path is not changed.
One direct call in 64 has its first record read on the CPU and counted when its second or third count is not 1 (the
sample line's `checked first records`); a scene where that count rises needs its pipelines clamped. Another port
found such records at a shore and at sea (ground, water and shadow casters missing until they ran as (x, 1, 1)).

The game's transitions of its buffers into INDIRECT_ARGUMENT become UAV barriers (buffers rest in COMMON), and a UAV
barrier orders shader stores, not the argument fetch. So before a direct ExecuteIndirect the list gets one enhanced
global barrier from earlier stores and copies to the argument fetch (ClampBarriers.BeforeDirect), once per segment
and again after any work that may write memory. Without enhanced barriers every record is clamped.

## Measured

| What | Result |
|---|---|
| Direct records, default pipelines | about 770,000 of a boot's 1.3 million mesh ExecuteIndirects |
| Direct records, every mesh pipeline | a stretched band across the picture in 2 of 40 frames (before the argument fetch waited for earlier writes) |
| Direct records with the graphics heap in video memory, Move around prompt | one-frame bands and smears in 17 of 194 frames without the wait, 0 of 388 with it; queue #1 about 6% busier with it |
| Work budget with the CAS limited to 64 tries | about 1,000 records a present ran empty with the counter below 2 million: buildings, peds and terrain missing |
| Batch over a boot | about 5 million clamps replaced by 340 thousand passes; two scenes from 303.9 to 241.7 and 149.7 to 119.9 ms of queue #1 a frame |
| Clamp records alone in bounds, stale culling output | the opening cutscene lost the device at about 300 s |
| Mesh records by their second and third counts (`--mesh-record-census`), opening cutscene | 240,871 mesh draws: 43,109 records (x, 1, 1), 197,762 with a first count of 0, none with a second or third count of 0 or above 1; direct 165,518 draws, batched 52,786, gathered 157, the game's own DispatchMesh 22,410 |
| The census asking VirtualQuery before each read | 2 to 7 s a frame from the first mesh draws on (about 4,000 a frame, on the game's recording threads); read through ReadProcessMemory instead |

## Options

| Option | Meaning |
|---|---|
| `--direct-indirect off\|<text,...>` | pipelines whose mesh records run unclamped; `off` clamps every record |
| `--indirect-gather` | gather (off by default) |
| `--indirect-gather-relaxed` | narrower writer rules: a known-range write holds back only overlapping arguments, a dispatch that stores to no buffer is no writer. Drew lights as squares in some boots. |
| `--indirect-batch`, `--no-indirect-batch` | batch (sets gather); the second keeps one clamp pass per ExecuteIndirect |
| `--indirect-work-budget <n>` | the budget per recording (default 134,217,728); `--snapshot-self-check` counts the records it runs empty |
| `--no-clamp-enhanced-barriers` | the three legacy transitions; `--clamp-enhanced-barriers` is still accepted |
| `--mesh-launch` | mesh launch (off); pipelines are built again, so warm the cache before measuring |
| `--empty-indirect-after-skip` | a list's ExecuteIndirects after a dispatch skipped for a stand-in run nothing |
