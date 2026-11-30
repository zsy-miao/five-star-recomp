# D3D12.X diagnostics

The shim's own tools for GPU faults, hangs and wrong pictures. Which tool answers which question is in
[debugging](debugging.md); this page says what each one records. Overview: [D3D12.X shim](d3d12x-shim.md).

```mermaid
flowchart LR
  fault["device removed / hang"] --> dl["debug layer, DRED"]
  fault --> qp["queue progress<br/>always on"]
  qp --> bc["breadcrumbs<br/>which operation"]
  wrong["wrong picture"] --> trace["draw trace, probes"]
  wrong --> watch["watched targets<br/>and addresses"]
  wrong --> probe["probe programs"]
```

## Debug layer

`--d3d12-debug` turns on the D3D12 debug layer before the device is created (`--d3d12-gpu-validation` adds GPU-based
validation) together with DRED auto-breadcrumbs and page-fault reporting. Without the Graphics Tools optional feature
(`d3d12SDKLayers.dll`) only DRED is on, with a warning.

| Part | Behaviour |
|---|---|
| Messages | ID3D12InfoQueue1 callback on the calling thread: errors and corruption with the mapped frames that made the call, warnings as warnings, the rest as details; without the callback the stored messages are drained after a failed creation |
| Denied | #245 CREATEINPUTLAYOUT_TYPE_MISMATCH: translated vertex shaders declare every attribute float4 and read bits with `asuint` |
| Removal | a private fence waiting for UINT64_MAX notices it; the reason, stored messages, DRED breadcrumbs and page-fault allocations are logged once |
| `--table-census` | `TableRewrites`: view records the window mirror found changed twice with no submission begun between, changed between their bind and their submission (expected: the console reads records at execution), and changed while a submission that mirrored them may still run on the GPU, by that submission's pipeline (a lower bound); views the shim wrote anew per slot, with the game code that asked for the first ones at slots 12 to 16 |
| `--mesh-record-census` | `MeshRecordCensus`: mesh records by their second and third counts ((x, 1, 1), x = 0, a count of 0, a count above 1), per pipeline and per way the draw ran (direct, gathered, batched, clamped alone, launched, the game's own DispatchMesh); read from title memory on the CPU when the draw is recorded, so a GPU-written record shows what an earlier frame left. Totals on the sample line, every row at the end of the boot (`[mesh record census]`) |
| Cross-queue hazards | #1047 (a buffer still referenced by writes in flight on another queue) joined by `QueueHazards` with the buffer's range of title memory (`[buffer range]` lines), the two queues, the submitted list's pipeline and whether it waits on a cell written from the other queue; the 40 most frequent kinds every 2,000 messages and at the end (`[queue hazards]`). A lead, not a finding: the buffers are large. The callback holds the layer's lock, so nothing it calls takes the memory waits' lock |
| `--d3d12-skip list:20,queue:35` | the named slots do nothing and return 0, whatever handler is bound: bisection |
| `--d3d12-trace-queues` | the first 4000 submissions (with frame object and flags), queue Signal and Wait, CPU fence signals, numbered as they appear. Without `--shader-dir` a boot reaches the first frames in about 15 s, so a bisection step is cheap |

## Queue progress

Always on (`QueueProgress`). Each queue keeps its last 1,024 calls: ExecuteCommandLists with the draws, dispatches
and indirect executions its lists recorded and the last pipeline (named by its programs), and Signal and Wait (queue
slot 17) on game fences. A watch thread reads every queue's shim fence four times a second.

| Event | Logged |
|---|---|
| Submitted work not advancing for 1.5 s | once per stall, `[gpu] queue #n: executions done up to v of w, no progress for t s` (t from the last finished execution or the last idle poll), the oldest unfinished execution with its breadcrumbs, the last 16 calls (`NOT DONE` marks), the sampler's memory line |
| Device removed (every fence UINT64_MAX) | every queue as last seen, the removal reason (DEVICE_HUNG 0x887a0006 is a GPU timeout), the GPU's local and non-local memory groups, how much game memory is open in place |

**Breadcrumbs** (`--d3d12-breadcrumbs`, `GpuBreadcrumbs`). Before every draw, dispatch, ExecuteIndirect,
CopyBufferRegion, ResourceBarrier, Barrier and at Close, a list writes its recording's number and the operation's
index to a readback buffer with WriteBufferImmediate(MARKER_OUT), which waits for the work before it.

| Part | Rule |
|---|---|
| Recordings | each Reset to Close takes the next of 8,192 slots and keeps up to 65,536 operations (chunks of 512): kind, pipeline, group or draw counts, an ExecuteIndirect's signature (`CommandSignatures`, logged at creation) and argument address |
| Submissions | note in each recording the fence value they end at, so a list recorded again keeps both |
| Report | per recording in submission order: `not started`, `finished` or `STOPPED at operation n`, with an ExecuteIndirect's argument dwords as memory holds them |
| Unmarked work | clears, texture copies, queries and X-only slots show as the operation after them |

Each marker drains the GPU: a diagnosis mode, not for play.

## Readback aids

Debug only: they allocate and wait for the GPU. A probe's buffer is released only once its list was reset (the game
executes some closed lists again; releasing at the report removed the device, error #921).

| Option | Reads |
|---|---|
| `--d3d12-trace-draws` (`DrawTrace`) | the first 24 draws and 32 after each captured present: pipeline state, targets, viewport, scissor, depth view, vertex buffers and first vertices, graphics user SGPRs, the first 8 records of every table with the view each names, root views with 16 dwords. After each, the first target is copied in the list (`DrawProbes`) and summarized two presents later; each draw is wrapped in PIPELINE_STATISTICS1 and OCCLUSION queries (`DrawQueries`), naming the stage where pixels are lost |
| Census (`DrawCensus`) | at each captured present, every draw, dispatch and ExecuteIndirect since the last, by pipeline and first target, recorded or skipped |
| `--d3d12-trace-pipeline <text,...>` | in the frame after each captured present, up to 64 draws or dispatches whose pipeline name holds a text, without probes; an ExecuteIndirect with its first records, targets, depth view, bindings and the address-map state of each address; compute work by its compute pipeline with group counts and compute SGPRs. Lists with traced work name their queue at submission |
| `--d3d12-probe-traced` | each traced draw reads back its first target (floats: mean, largest, smallest per channel; 3D whole), a traced ExecuteIndirect the textures its records name before it runs, a traced Dispatch its tables' textures after it; a stencil plane as a histogram |
| `--d3d12-trace-records <offset[@byte],...>` | window records at these offsets from every user SGPR holding a window offset: record dwords, T# or V# base and map state, 10 dwords of a buffer, the game's own heap record at that index; `@byte` adds one dword of the V#'s buffer |
| `--d3d12-describe-views <index,...>` | at each captured present, the view last written at these desktop heap indices |
| `--dump-frame <n>` (`FrameStageDump`) | every target and UAV texture where a pass stops writing it, HDR exposed, normals and depth mapped (`StagePixels`; [loader](loader.md)) |
| `--watch-address <hex>[:bytes]` or `texture:WxH:format` | what reaches those ranges: DirectStorage writes and mappings and whether the texture takes them, GPU copies into it, and every 300 presents its bytes as magenta BC1, zero and other blocks: a texture that stays magenta while memory does not misses a write path |
| `--d3d12-watch-target WxH:format` | in the frame after each captured present, each pipeline's first write to targets of that shape, read back after it, up to `--d3d12-watch-limit` (16); plus a readback at the frame's first bind (before a first clear) and after the first clear. `--d3d12-watch-rendered` keeps only targets bound as render targets. R16 reads as halves; exact 0.0 and NaN counted per channel; 32-bit depth plane 0 as R32_FLOAT |
| `--probe-pipeline <text,...>` (`MeshProbe`, `MeshProbes`) | programs whose name holds a text are made with probe code: every load site marks a failed range check, an unmapped page or a record naming nothing; mesh groups append counts, m0, culled primitives, vertex 0 and site masks, pixel and compute waves their masks, pixel and colour (FIVESTAR_STAGE_PROBE), to a ring past the window flags. Programs are named `<name>.probe-<offset>`, so caches stay warm; sites in `<name>.sites.txt` |
| `--capture-presents 60,300`, `--capture-dir <dir>` | the presented plane read back at those presents once the queue is idle, summarized and written as `present-N.png`; never the window or the desktop |
