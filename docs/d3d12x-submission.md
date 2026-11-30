# D3D12.X submission and waits

How the game's lists reach the desktop queues, and how the console's memory waits and bottom-of-pipe writes are
kept. The console orders work across queues only by memory waits and fences and validates nothing; the shim's rule
is to never let the game see work as finished before the desktop GPU finished it, and never release a wait unmet.
Code: `src/FiveStar.Loader/Shims/D3D12X` (`MemoryWaits`, `ListSplits`, `ListSubmissions`). Overview:
[D3D12.X shim](d3d12x-shim.md).

```mermaid
flowchart LR
  rec["list recording"] -->|"wait after work"| split["ListSplits<br/>close segment, reopen with state"]
  rec --> submit["queue 35<br/>ExecuteCommandLists"]
  split --> submit
  submit --> met{"wait holds?"}
  met -->|"yes"| run["segment runs"]
  met -->|"writer submitted"| gpuwait["desktop Wait on<br/>writer's fence"] --> run
  met -->|"writer not yet submitted"| watch["watcher thread<br/>polls memory, signals fence"] --> run
  run --> bop["bottom-of-pipe writes<br/>WriteBufferImmediate"]
  bop -.->|"meets"| met
```

## Queues

| Queue | Created by | Shim |
|---|---|---|
| Direct | device slot 8 (0x148759ff8) | presents run on it |
| Four compute | device slot 48 (0x1475e7038 to 0x1475e7050) | flags reduced to DISABLE_GPU_TIMEOUT |

Queue slot 12 and the X form 35 unwrap up to 256 lists and run desktop ExecuteCommandLists; 35 ignores its frame
object and flags. Every queue signals a fence of its own after each submission (its shim fence), which waits,
throttles and [queue progress](d3d12x-diagnostics.md#queue-progress) read.

## Resubmitted lists

The console runs a list again while its previous submission still executes; the desktop drops such a submission
(debug-layer error #553). `ListSubmissions`: each list wrapper keeps the fence value of its last submission (+0xE00).

| Case | Handling |
|---|---|
| Same recording, still in flight | waited for on the CPU before it is submitted again |
| Same recording of cache flushes only, still in flight | left out of the submission (`OnlyOrders`): the flushes are barriers on no resource here, and the list does nothing |
| Reset since (a new recording) | not waited for on any queue: the indirect buffers the last recording reads stay with it (`IndirectBufferPool`) |

## Bottom-of-pipe writes

List slots 71 and 72 (`BottomOfPipeWrites`): a desktop WriteBufferImmediate in MARKER_OUT mode (after the list's
earlier work) at the desktop address of the game address. 71 writes a dword, 72 a qword; flags 1 or 2 write a
timestamp: a desktop timestamp query the list ends and resolves into a readback buffer, put on the console's 100 MHz
clock through the queue's calibration (on one line with QueryPerformanceCounter, which the game mixes it with in its
frame statistics, 0x140a1c290) and written to the cell from the CPU once the queue's fence passes (`GpuTimestamps`).
`--cpu-timestamps` keeps the CPU clock at recording, which told the game the work was done before it ran; a copy list,
which takes no timestamp query, still gets it. The game writes a per-frame array of 18
dwords (0x144ed46a3) and query results (0x142482b31). None feeds the transient pool's retire tokens, which complete
through the queue fences (0x144dad000, 0x142474880). Counted: written, skipped for an unknown address, CPU-clock
timestamps.

## Memory waits

List slots 73 and 74 (`MemoryWaits`): the queue does not go on until `(memory & mask) op value` holds, `op` a
D3D12_COMPARISON_FUNC. Slot 74 compares all 64 bits; its fourth argument is flags. The game waits on frame cells: a
record's +0x50 cell must reach the frame number (0x144e39e60), written by other queues with slot 72 (0x1406c6630,
0x1407d2150), and the progress cell 0x1475e75d0 that the CPU writes. Flags name the command-processor engine the wait
holds (0 draw; 1, which the game passes, and 2 the fetch engines); kept in `ListMemoryWaits.Flags`.

| Step | Rule |
|---|---|
| Record | a list notes its waits (`ListMemoryWaits`); a wait on a cell the same list wrote earlier with a meeting value, NEVER and ALWAYS are dropped |
| Split | a wait after any command closes the desktop list as a segment and recording goes on in another on the same allocator, state set again (`ListReplayState`: heaps, roots, pipeline, topology, buffers, targets, viewports, scissors, blend factor, stencil ref, depth bounds; not open queries). A wait at the start or right after another joins the segment. After victory-gta6 |
| Submit | a list with waits goes alone after the lists before it; segments run in queue order, each after its waits |
| Ordered by the writer | when a submission that writes a meeting value is already on a queue (writes stamped per segment with the queue's shim fence, `MemoryWaitWriters.Ran`, `MemoryWaits.SegmentRan`), the waiting queue gets a desktop Wait on that fence; nothing when the writer is earlier on the same queue (`MemoryWaits.AfterWriter`). A write of a list cut at its waits is never stamped with its whole submission (no segment fence exists on a queue's first submission): its readers are watched in memory. The writer history holds the submission (queue, thread), never the list: the game frees its lists |
| Watched | waits whose writer is not submitted yet (the game submits some readers first, from the same thread) and cells no list writes: the queue waits on its own fence, which a watcher thread signals once memory holds. Per queue: one shared fence held writers behind unrelated waits |
| Signalled | every ticket a queue waits for is signalled, by the watcher or at once when the device is rebound; a watch that throws releases every pending wait |

Wait checks read memory without VirtualQuery: a page in a mappable reservation must be mapped, other memory must be
in the address table. Writers are remembered four deep (`WriterHistory`): the game records the next frame's write
while the last is still queued.

## When the CPU blocks

The console's ExecuteCommandLists, PresentX and Map never block, and the game submits and presents from one thread.
Where the shim blocks that thread, the awaited work can stand behind a wait whose writer the same thread submits next:
a cycle of ours. The shim's blocks give way, not the waits:

| Block | Gives way by |
|---|---|
| Present recorder, back buffer's last copy | never waits: a frame whose allocators are all queued takes another (16 at most) |
| Present throttle, swap-chain latency wait | stop waiting for work behind a wait whose writer is not submitted (`MemoryWaits.Starves`) |
| Resubmitted list, capture, screen sample, CopyPageMappings, Map | asks every 2 ms whether its work stands behind such a wait; then, when the blocked thread submitted last or nothing was submitted for 250 ms, those waits are released: an error, logged with list, cell and writers (`MemoryWaits.CpuBlocked`) |
| A wait unmet after 5 s | released and logged as an error with every queue's front wait |

The sample line's `memory waits:` part and `MemoryWaitTable` (by pipeline, queue, flags, cell kind and outcome; the
24 most frequent at Dispose) count how each wait ended.

## Measured

| Boot | Waits | Result |
|---|---|---|
| Cutscene and prompt, three capture runs of 40, waits held | 9,987, 8,423 waited for on the GPU | none released unmet, no timeout, no CPU block had to give way |
| Whole submissions only (before segment stamps) | 1 of 8,195 ordered by the writer's fence | most writer lists hold waits of their own |
| Per-queue fences against one shared fence | story-load timeouts from 17 to 0 | the first frame's waits take 0.5 to 5 s |
| Releasing at presents (`--release-waits`, before) | 445 unmet at presents (`PackInstances` 142, `VisHair` 116, `InterpolateStrandStyle` 40) | hair strands exploded, frames washed red |
| Releasing everything a cycle could hold | about 85% of queue-holding waits unmet each frame | readers ran on memory still being written |

## Options

| Option | Meaning |
|---|---|
| `--release-waits` | the old behaviour: waits released unmet by time and place (250 ms past a present, by the throttle, before a CPU block, for the present recorder). With it: `--keep-all-waits`, `--keep-waits <reason,...>` (those release paths keep their waits: Present, PresentHold, Throttle, CpuBlock, PresentBlock), `--keep-waits-at-present` (a present holds pending waits) |
| `--present-wait-idle <ms>` | no submission for this long counts as a blocked CPU (default 250): the cycle check above, and with `--release-waits` the release of waits held past a present |
| `--cpu-timestamps` | list slot 72 timestamps from the CPU clock at recording, as before the GPU timestamp queries |
| `--watch-all-waits` | watch every unmet wait in memory; no ordering by the writer's fence |
| `--no-split-at-waits` | hold no wait recorded after work instead of splitting |
| `--serialize-queues` | a test: every submission first waits on the GPU for every other queue's work; a fault that goes away is a cross-queue ordering fault. A wait whose writer the waiting queue submits later holds until its 5 s timeout |
| `--retire-waits-all-queues` | a test: a submission holding the game's retire write waits for every other queue |
