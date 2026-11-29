# Debugging

Four tools find faults. Each one sees a different set of them.

| Tool | Sees | Use it for |
|---|---|---|
| The loader's fault reporter (`fivestar-loader --run`, [below](#running-the-executable)) | hardware exceptions whose first 12 frames include a mapped image, from inside the process: image RVA, `.pdata` function, code bytes, registers, the last traced shim calls | faults in game code. It is the first thing to read. |
| `fivestar-dbg` (`src/FiveStar.Debugger`) | every exception in the process, from outside it, at first and second chance: module loads, debug output, symbolised stacks, minidumps, the page heap | faults inside coreclr, ntdll's heap manager, a driver or the fault reporter itself, heap corruption, and crashes that leave no log |
| `--d3d12-debug`, `--d3d12-gpu-validation` ([d3d12x-shim.md](d3d12x-shim.md#debug-layer)) | D3D12 API misuse and GPU faults: debug-layer messages and the DRED report after a device removal | `DXGI_ERROR_DEVICE_REMOVED`, hangs on the GPU, wrong descriptors or barriers |
| `--aftermath [dir]` ([below](#aftermath)) | GPU faults on NVIDIA as the driver saw them: faulting GPU address and resource, the shaders running, event markers | a removal DRED and the debug layer say nothing about |

## fivestar-dbg

```powershell
fivestar-dbg [options] [--] <program> [args...]
fivestar-dbg --debug-heap --break-on AccessViolation --dump-on-crash crash.dmp `
  --symbols "srv*C:\symbols*https://msdl.microsoft.com/download/symbols" `
  -- fivestar-loader --load $dump\game.exe --run --log run.log
```

| Option | Meaning |
|---|---|
| `--debug-heap` | ntdll's debug heap and the full page heap, for this process only (below) |
| `--break-on <code,...>` | a full record (registers, stack) already at first chance; hex codes or names (`AccessViolation`, `HeapCorruption`, `StackOverflow`, ...) |
| `--symbols <path>` | folders and `srv*<cache>*<url>` entries; default `_NT_SYMBOL_PATH`, else exports only |
| `--dump-on-crash <file>`, `--full-dump` | a minidump at the first second-chance or `--break-on` exception; with all process memory |
| `--log <file>` | a copy of the output |
| `--loader-log <file>` | the fivestar-loader log; default the program's own `--log` value |
| `--children` | also debug the processes the program starts (`DEBUG_PROCESS`) |
| `--timeout <s>` | end the program after s seconds (exit code 124) |

The exit code is the program's. The tool builds for NativeAOT (`IsAotCompatible`); it calls kernel32, ntdll and
System32's dbghelp through `LibraryImport`.

### Behaviour

- **Exceptions.** Each first-chance exception is one line: chance, code and name, address, `module+offset`, symbol, and
  for an access violation the access and address. After 20 of one code they are only counted; the totals come at the
  end. First-chance exceptions go back to the program (`DBG_EXCEPTION_NOT_HANDLED`). A second-chance exception gets a
  full record with every thread's stack.
- **Breakpoints.** ntdll's startup breakpoint passes silently. Any later one (a heap check, a verifier stop, an
  `__debugbreak`) gets a full record and is stepped over, as a debugger's `g` does.
- **.NET hosts.** An unhandled exception in a .NET process (the loader is one) ends it through the runtime's fail-fast
  without a second chance, so `--break-on` is what gets the stack and the dump.
- **Stacks.** `StackWalk64` unwinds through the `.pdata` of every image dbghelp knows. JIT code has no image; the walk
  stops at the first frame outside an image.
- **Images the loader maps.** The OS never reports them. At each report the tool reads the new lines of the loader log
  (`== loading <path>`, `mapped <name> @ 0x<base> (size 0x<size>`, `unloaded <name>`), registers those images with
  dbghelp and names addresses in them as `game.exe RVA 0x1234 (mapped)`.
- **Symbols.** A name dbghelp takes from the export table is marked `(export)`: it is the nearest export, possibly a
  different function. System32 has no `symsrv.dll`, so for `srv*` entries the tool reads the image's CodeView record
  and downloads `<pdb>/<GUID><age>/<pdb>` into the cache (symstore layout) the first time a module appears in a report.

### Debug heap

Nothing system-wide changes, and no registry key is written:

| Mode | How | Catches |
|---|---|---|
| default | `_NO_DEBUG_HEAP=1` in the program's environment, which turns off the debug heap ntdll enables for every process started under a debugger | nothing extra: the heap behaves as in a normal run |
| `--debug-heap` | no `_NO_DEBUG_HEAP`, so tail checking, free checking and parameter validation stay on; and at the create-process event, before any user-mode code runs, `FLG_HEAP_PAGE_ALLOCS` (0x02000000) is set in the debuggee's `PEB.NtGlobalFlag` (offset 0xBC). ntdll then loads verifier.dll and logs `page heap enabled with flags 0x2` (full page heap) | an overrun of a block whose size is a multiple of 16 faults on the writing instruction (guard page); other overruns and writes after free are reported as a verifier stop at the free |

The full page heap costs at least two pages per allocation; a long game run under it needs memory to match.

### Output

```text
[   0.025] 40756 page heap on
[   0.027] 40756/54844 debug: Page heap: pid 0x9F34: page heap enabled with flags 0x2.
[  12.435] 40756/54844 first-chance c0000005 AccessViolation at 0x7ff975a9ca06 ntdll.dll+0x16ca06 ntdll!_memset_spec_avx_ermsb+0xc6 (write at 0x2f9a4767000)
[  12.437] 40756 exited with 0xc0000005 (c0000005 AccessViolation)
```

Tests (`tests/FiveStar.Debugger.Tests`, Windows): the test assembly is also the debuggee. An access violation in ntdll
is reported with module, symbolised frame and a minidump; a one-byte heap overrun passes unnoticed on the normal heap
and faults on the write under `--debug-heap`.

## Transient pool watch

`fivestar-loader --watch-transient` follows the game's transient-memory pool, the per-frame memory its command-list
contexts take constants and small objects from (set up at 0x14247ac20; globals pool base 0x1475DF1B8, block records
0x1475DF1C0, count 0x1475DF1C8, block size 0x1475DF1CC). Each 0x58-byte block record holds the block's address
(+0x10), its retire token (+0x18) and a list (+0x48) of 0x18-byte nodes {next, pooled allocator or list, token}
stored inside the blocks: 0x140188430 links one when a context takes a pooled allocator, and 0x144e9b480 (or
0x1450b8970) walks the list when the block is taken again, then starts a new one in the block's last 0x18 bytes. The
story-load faults at 0x144e9b4b2 read such a list with garbage nodes (0x2, 0x200000001).

Every 5 ms a thread walks every list; a next pointer outside the pool or an object pointer outside user space, seen
on three polls in a row, is logged once with the block, the node and the 0x60 bytes around it, followed by every
queue as last seen ([queue progress](d3d12x-shim.md#queue-progress)). Root CBV, SRV and UAV addresses (list slots 41
to 46) that fall in the pool are kept in a ring of 4,096 with the list's pipeline; the report lists the newest 24 in
the corrupted block, which names the GPU work that used it. The game's code is read, never changed.

With `--d3d12-breadcrumbs` as well, the watch copies every recording's marker before each check, keeps the copy from
the last clean check, and copies them again after the check that first sees the corrupted node. The report lists the
operations between the two (done, or still running at the second copy) with their pipelines, which bounds the GPU
work that wrote the node to that window. Each marked draw, dispatch and ExecuteIndirect also has its user data
searched for dword pairs whose 48-bit value reaches into the pool (a root descriptor's address, or a V#'s base with
its stride and record count in the next dwords); a ring keeps 65,536 of them with the operation and its pipeline, and
the report lists those of the window's operations that reach the corrupted block, then the newest of any operation.
Buffer UAVs in descriptor tables count too: each UAV's game range is kept by the desktop index its record names,
and a user dword that points at the window's view records is read as a table whose first 16 records are checked;
their entries show the record's words as the program reads them (desktop index, stride, num_records, OOB_SELECT).

**Lifetime check.** With both flags, each recording whose operations reach a transient block (root addresses, user-data V#s, table UAVs) is kept per block, and a range over more than 8 blocks (the game's whole-pool raw view) in a separate ring. When a block record's retire token (+0x18) changes, the game has taken the block again; every kept recording of it that has not completed on its queue's shim fence, or was never submitted, is logged as `[lifetime]` with its queue, how many submissions behind it is, the last slot-74 retire write and its pipelines (the first 24), and counts follow every 10 s.

**Store trace.** `--trace-pool-stores` gives programs made on demand a FIVESTAR_STORE_TRACE id (and their own program cache identity). Their global stores and atomics into up to 8 address ranges (the transient pool; the game heap allocation that holds the block records, the fixed-size pool pages and their descriptors), and their buffer stores and atomics through up to 8 views over the pool, append {program, address or offset, value} to a ring of 65,536 entries at window offset `PoolStoreTrace.TraceBase` (rdna_prelude TRACE_BASE). A transient report lists the newest entries into the corrupted block; global stores outside the pool are logged as `[store trace]` as they appear (the first 3 per program, 64 in all), and a structured loop that reaches the loop guard logs its program once (and again at 1,000 hits). Boot 14 named the writer of the story-load corruption this way: InstanceCulling~CS_Prop_BatchCull, whose 20-byte DRAW_INDEXED InstanceCount increments, through the game's whole-pool raw view, ran past its argument region into a block's end node. The cause was the translator: the program sets s43 = s60 + 4 (the base of its argument array) and adds index * 20, but a v_cmp into s[42:43] on another path made the translation read s43 as that mask's high half (mask tracking is by emission order), so the atomics landed near the pool's start. The high dword of a wave64 mask is now a variable every mask write sets (cs_mask_high_half_path_w64); boot 18 ran past 200 s without corruption. Constant-buffer loads past their descriptor (they read 0) and loops that reach the loop guard are also logged.

## Hang watchdog

The game ends itself when its main loop stops for 30 s. A watchdog thread (0x142215a60) checks once a second that
the heartbeat at 0x1471B6338 moved; the main loop writes a QueryPerformanceCounter value there each frame
(0x1422159f0, called from 0x140120790, 0x140c9e350 and the wait loop 0x141c82b20). After 30 checks without a move it
calls the handler at 0x1471B6348, if one is set, then writes to address 0. A pause flag (0x1471B6330, set for event
0x24 and cleared for 0x25 by 0x1422159c0) stops the count.

During the story load the main state machine (object 0x1471273A0, state at +0x10, next state at +0x12) enters state
3, whose entry 0x140812620 goes straight to state 4 when the loading screen flag 0x147453ED4 and byte +0x1B3 of the
session object at [0x14AAE3B70] are set. Otherwise, the usual case for a fresh load, it stops the loading screen
first: 0x1423cf6a0 sets the handler to 0x1423cf620, which reports `GPU Loc Sig` and writes 0x4D8BD421 to address 0,
then waits without a limit (0x1423ceeb0) for the loading-screen render thread (0x1423cefe0) to signal the end of a
frame (event 0x14A210CF8). That thread renders through 0x1443c38a0 and waits for each of the five `Subrender:%02u`
workers (0x1443c4140). While it waits no heartbeat is written, so a loading-screen frame that takes more than 30 s
ends the game with `GPU Loc Sig`.

Two causes were seen. Workers that fault in the game's pool allocators (the transient-pool corruption) never return.
And workers slept in the loader: a small compute stand-in waited up to 250 ms at its first use even while its
programs were still being made on demand (55 to 73 s on average during the story load), and a loading-screen frame
met hundreds of them, so all five workers slept for more than 30 s. A first use now waits only when the programs are
ready. Waits a game thread can reach inside the loader register with `BlockingWaits`, so a stack that ends in JIT
code still names the wait (`(waiting in ... for N ms)`). This covers pipeline creation, the compile host and pipeline
host, the program index and cache identity, present pacing (swap-chain latency, GPU frame throttle, the recorder's
fence), XAsyncGetStatus, XTaskQueueDispatch and storage reads. w66's main thread sat in a compile-host request that
showed only as an OS wait. Entering a wait allocates nothing: each thread has one slot, and a nested wait restores the
outer one. The stall line gives the time spent in each since the
heartbeat last moved, over all threads (a wait still running shows in its thread's stack instead), then the totals
since the start: those are a whole boot's, so seconds of them say nothing about one stall.

`fivestar-loader --watch-hang` reads these globals every 100 ms and logs the main state, the loading-screen flags,
the session byte, the pause flag and the handler when they change, a heartbeat that moves again after 2 s or more, and
the loader counters and every thread's stack (64 frames, with thread names) when the heartbeat has stood still for 5,
15 and 25 s. With it the loader keeps shims on the game's CreateEventW/A/ExW, CreateSemaphoreW/ExW, SetEvent,
ReleaseSemaphore, ResetEvent, CloseHandle, WaitForSingleObject(Ex) and WaitForMultipleObjects (`WaitObjectShims`, removed otherwise), and the dump lists
every thread blocked a second or more in one of those waits: the handle, the timeout, how the object was made (event
kind or semaphore counts, creating thread and time, the game frames of the creating call) and whether it was signaled
since, how often and by which thread last (`WaitObjects`), its last 12 operations (signaled, reset, wait, woke, timed out, abandoned, with the thread, the time before the dump and the game's calling address, the innermost frame only: a signal another wait took or a reset dropped shows there; a wait on several objects records its timeout on each), and the game frames of the waiting call (a wait on several names them all, "one of N" or "all of N"). A handle the shims did
not see made is named when it is a thread's (a join). Frames come from a scan of the thread's stack for return addresses
into the game (`ReturnAddresses`; only values whose call bytes lie in an executable section of the image, by its headers, and then in committed readable code, so never in an execute-only section; the section test comes first because stacks hold many pointers into an image's data, and the VirtualQuery for each one took two thirds of the shims' time on the game's threads during a world load, enough to stutter an animation): a walk stops in the shims' generated code, and #13's first report named no creator. A stall whose waiter sits on an object nobody signals any
more (a lost wake-up) then names that object and its creator. For each thread in the game's fence wait (0x144fb0ad0) it also names what the wait depends on
(`StallCulprit`): the queue that was asked to signal that fence to the awaited value and the last six executions it
was given before that Signal, newest first, each with its last pipeline and whether it finished, and any Wait on another
fence among them; or, when no queue was asked yet, the fence's last Signal. The queues keep their last 1,024 calls in
any case (`QueueProgress`), so this costs nothing until a stall. The game's code is read, never changed.

## Memory map

`fivestar-loader --memory-map <s>` walks the address space (VirtualQueryEx) every s seconds and logs `[memory]` lines:

| Line | Holds |
|---|---|
| `#n` | private commit by owner: `XMemVirtualAlloc` (plain allocations of that shim), `XMemAlloc` blocks, heaps (process heaps and blocks with a heap segment signature), game images, everything else as `anonymous`; the managed heap's commit (part of the anonymous); mapped and image commit |
| `private by protection` | 0x4 read-write, 0x404 read-write write-combined (upload and custom heaps), ... |
| `anonymous by size` | counts and bytes per size class, and the committed sizes that hold the most |
| `heaps` | HeapSummary of every process heap |
| `heap segments by heap` | the private bytes labeled heap, by the heap each segment belongs to (HEAP_SEGMENT.Heap), top 5, each named: the process heap (every CRT's malloc, the game's shipped one and the loader's native memory), made at a game frame (`HeapCreate` from mapped code passes through `HeapShims`), or made by a system or driver DLL. A 15.6 GB machine held 9.02 GB in 601 heap allocations after 18 minutes with nothing to say whose (issue #13) |
| `since the last map` | new and gone allocations, by owner and size |
| `largest` | the 20 largest: base, owner, committed of reserved, protection; an anonymous one with the modules its first page points into (`[nvgpucomp64.dll x3]`) |
| `gpu memory` | QueryVideoMemoryInfo per adapter: local and non-local usage and budget |

A walk of 200,000 to 300,000 regions takes 0.4 to 1 s. `--min-free-memory <GB>` and `--max-commit <GB>` poll the machine
every 0.25 s and end the process with a last map (exit code 5). A removed desktop device ends the process too (`DeviceLoss`, exit code 6): at the first sign (a queue fence reading
UINT64_MAX, a present failing with a removal code, the debug layer's removal event) new submissions are dropped and, 3 s later, after the removal reports are written, the process ends. After w80's removal the game went on until commit about 106 GB; on a 16 GB machine that is a swap storm.

**Story load, before the compile budget** (RTX 4090, 64 GB, programs on demand): private 17 GB at 47 s, 26 GB at 96 s,
54 GB at 147 s, 60 GB at 165 s; the growth is anonymous memory in power-of-two regions, almost fully committed (8 GB,
4 GB x4, 2 GB x5, 1 GB x4). They are the NVIDIA compiler's arenas: six driver compiles of 1 to 3 MB mesh-shader
pipelines ran on the build threads (stacks in nvgpucomp64.dll under CreatePipelineState) from 100 s on, each growing
its arena 1, 2, 4, 8 GB. Everything else stayed flat: heaps 1.5 to 2 GB, `XMemVirtualAlloc` 4.5 GB, game images
0.2 GB, managed heap 1 to 1.5 GB, write-combined 5.2 GB. [d3d12x-pipelines.md](d3d12x-pipelines.md#stand-ins) has
the compile budget.

**Write-combined private memory is video memory.** On the RTX 4090 the driver maps device-local allocations into the
process as committed private write-combined regions (0x404, often 32 MiB): 400 default-heap textures of 1 MB added
400 MB of write-combined private memory, 400 MB of private bytes and 400 MB of GPU local memory, and 2 MB of working
set. A cold boot's grew from 5 to 12.6 GB after the story load step for step with GPU local memory (non-local flat).
It is charged to commit but not backed by RAM, so the sample summary names it inside private bytes, and the compile
ceiling leaves it out.

**Commit by category.** Each sample line splits private bytes (`CommitAccounting`): the video memory mirror
(write-combined, of it the placed texture heaps), the managed heap's commit, the game memory buffers' spans, and the
rest, the driver's and native memory, beside the running compiles' expected arenas. Outside private bytes it gives the
XMem pages (pagefile-backed sections, of them the spans section heaps are open over) and the helper processes.

Two of the loader's own shares are kept down. A spare command allocator (lent while the game's allocator backs another
recording list, `SpareAllocators`) holds the memory of its largest recording; one not lent over 120 resets of its game
allocator is released, counted in the sample line's `command objects`. The managed heap runs with
`System.GC.ConserveMemory` 5 (the loader's project file): the GC compacts the large object heap once it is half free
space rather than keep the fragmented commit.

## Aftermath

`--aftermath [dir]` (`AftermathCrashDumps`) writes NVIDIA Nsight Aftermath GPU crash dumps. The SDK is not shipped:

1. Download the Nsight Aftermath SDK from https://developer.nvidia.com/nsight-aftermath (NVIDIA developer login).
2. Copy `lib\x64\GFSDK_Aftermath_Lib.x64.dll` next to `fivestar-loader.exe`, pass `--aftermath-dll <path>`, or set
   `NSIGHT_AFTERMATH_SDK` to the SDK folder. Without it the loader logs one line and runs on.
3. Run with `--aftermath` (folder `aftermath`) or `--aftermath <dir>`; add `--aftermath-markers` for an event marker per
   draw, dispatch, ExecuteIndirect, copy and barrier (`Draw 0x<pipeline> <programs>`), with a context handle per desktop list (a split list gets its own), and call stacks (only while the Nsight Aftermath GPU Crash Dump Monitor runs). Markers cost CPU
   per operation; leave them off for timing-sensitive boots.

| Step | What happens |
|---|---|
| Loader start | `GFSDK_Aftermath_EnableGpuCrashDumps` (DX; deferred shader debug info only with `--aftermath-shader-info`). The API version is found by asking 0x3ff down to 0x200 until the DLL stops answering `FAIL_VersionMismatch` |
| Device creation | `GFSDK_Aftermath_DX12_Initialize` with flags 0 by default; `--aftermath-markers` adds markers and call stacks (0x40000001), `--aftermath-resources` resource tracking (0x2, names the resource at a page fault), `--aftermath-shader-info` shader debug info (0x8). Shader debug info and resource tracking took boot w181 from about 28 to 45 GB working set by present 937 (84,000 pipelines). The D3D12 debug layer makes it fail (`FAIL_D3DDebugLayerNotCompatible`): dumps still come, without those |
| Pipeline creation | each shader's `GFSDK_Aftermath_GetShaderHash` over its DXIL is noted with the pipeline |
| GPU fault | `crash-<time>.nv-gpudmp`, `shader-<id>.nvdbg` per shader the GPU ran (with `--aftermath-shader-info`), `shaders-<time>.tsv` (hash, stage, pipeline, programs); the log gets `[aftermath] crash dump:` with the device status, the faulting GPU VA and the resource there, the active shaders named by our pipelines, and each context's last marker |
| Device loss | at the first sign (fence, present, debug layer, texture upload), and at a fault in the process once the device is gone (the game's int3 ends the process before the 3 s): `[aftermath] at <sign>: device status, crash dump status`, the `GetPageFaultInformation` result and address, then up to 15 s waiting for the dump, and `[aftermath] crash dump status ...` with the outcome (`NotStarted`: the driver reported no GPU fault) |

`--aftermath-selftest` (with the same `--aftermath*` options, no game) checks the path on the machine: crash dumps on,
a device on the first NVIDIA adapter, then a compute program writes through a root UAV at the address of a buffer
released before the dispatch, a page fault that removes only this process's device. It reports as a boot does and
exits 0 only when a dump was written. On the RTX 4090 (driver of 2026-11, SDK 2026.3) the light mode names the fault
address and the shader (`selftest:page-fault-writer`); `--aftermath-resources` adds the resource there (the released
buffer's address and size) and makes `GetPageFaultInformation` answer; `--aftermath-shader-info` adds its `.nvdbg`.

Open the dump in Nsight Graphics (File > Open, `.nv-gpudmp`). Add the dump folder to its shader debug info search
paths (Tools > Options) so it finds the `.nvdbg` files; the shaders then show at the faulting instruction.

## Unknown

- Aftermath: the summary's struct offsets are those of SDK 2026.3 (API version 0x21B); a release that reorders them
  garbles that log line, not the dump.
- Whether ntdll keeps honouring `PEB.NtGlobalFlag` set at the create-process event in later Windows releases (checked
  on Windows 11 build 26200).

## Option details

What the loader options of this page do in full; [loader.md](loader.md#running-it) lists every option in one line.

| Option | Meaning |
|---|---|
| `--aftermath [dir]`, `--aftermath-dll <path>`, `--aftermath-markers`, `--aftermath-resources`, `--aftermath-shader-info`, `--aftermath-selftest` | NVIDIA Nsight Aftermath GPU crash dumps (`.nv-gpudmp`, `.nvdbg`) into `<dir>` (default `aftermath`) and a summary in the log; needs the user's `GFSDK_Aftermath_Lib.x64.dll` (next to the loader, `--aftermath-dll`, or `%NSIGHT_AFTERMATH_SDK%\lib\x64`; one warning when missing); the device features are off by default (flags 0): markers name each operation's pipeline and cost per draw, resource tracking and shader debug info cost GBs ([debugging.md](#aftermath)) |
| `--pix-capture <n,...>`, `--pix-capture-dir <dir>` | PIX GPU captures: the newest `WinPixGpuCapturer.dll` under `%ProgramFiles%\Microsoft PIX` is loaded before the device (one warning when PIX is missing: `winget install Microsoft.PIX`); capture N runs from present N-1 to present N (`PIXBeginCapture2`/`PIXEndCapture`), the frame `present-N.png` shows, into `<dir>\present-N.wpix` (default `pix-captures`) |
| `--d3d12-breadcrumbs` | a GPU marker before every draw and dispatch, so a stalled queue names the operation and pipeline it stopped at ([d3d12x-shim.md](d3d12x-shim.md#queue-progress)). Every operation of a recording is kept (chunks of 512, up to 65,536): a stop names its kind, counts (an ExecuteIndirect's max count, argument buffer offset and arguments), pipeline and the window offsets of its root tables; the loader's own pipelines are named `loader:<what>` (indirect clamp, UAV fill, rectangle-list variant, depth-twin copy) and an unnamed one says so |
| `--gpu-timings` | GPU time per pass (#40): a pass is a run of work in one command list between render-target changes, a switch between draws and dispatches a change of compute pipeline (so each compute program is timed alone), a split at a memory wait (the queue's wait between the list's segments is its own pass, `(memory wait)`, not the previous one's), or our argument clamp before an ExecuteIndirect (its own pass, `loader:indirect-clamp`, before the execution's), named by its first pipeline's first program (container prefix and hash dropped); each pass begins with a timestamp query, Close ends the last and resolves the list's block of 256 into a readback buffer, and a thread reads each submission 50 ms after its queue fence passed (no GPU wait). The sample line ends with "gpu over N frames: queue #n busy X ms/frame (passes (all work up to the next target change), named by their first pipeline: pass A ms, ...)", the 10 largest per queue per frame: a graphics pass holds every draw up to the next target change, so its name is its first pipeline's and not the one that took the time (w577: an empty pixel shader for the 48fb7423 pass's namesake left the 39 ms pass as it was). `--gpu-timings-pipelines` also begins a run at every pipeline change (blocks of 1,024 queries) and adds "top pipelines, all queues: PS + MS A ms, ..." (15 largest), then "all queues: some queue busy U of the S ms/frame their work spanned, none I" (each recording's span placed on the CPU clock by its queue's clock calibration, taken again every second: how long no queue had work while the frame's work was in flight), and the recordings without a free block, read after their block was reused, or with more than 63 passes (later boundaries extend the last pass, named with `+rest`). One query per pass, not per draw (`GpuTimings`). A pass's time runs to the next timestamp, so it includes what the queue waited for there (earlier work draining at a barrier): CS_HairTileClassify showed 33 to 38 ms a frame for one dispatch that replays in 0.011 ms ([physical-memory.md](physical-memory.md#the-ceiling-twins-that-are-never-synced)). Then "work per frame" for the passes shown: dispatches and their groups (largest X x Y x Z), and indirect executions with their most records and, from the first two clamped executions per pipeline per frame, the first clamped record copied to a readback slot and read at the next report (`WorkShapes`) |
| `--frame-log <n>` | the CPU side of every n-th frame and of every frame of 250 ms or more (#39): `[frame] present N: X ms = game G (our submit path S, of it texture refresh R, waits for lists' previous runs W, depth-twin preludes D; descriptor mirroring M; GC pauses C in a/b/c collections of gen 0/1/2, A MB allocated) + present P (latency wait, retire wait, copy submit, Present)`. Submit and mirroring are summed over every thread that ran them. W is the CPU blocked at a submission until the GPU finished that list's previous run (a list the game submits again while it still runs): the GPU's backlog, not our work. After VIctory's frame log (facts only), which placed that fork's render thread in its submit path for 257 of 292 ms a frame (`FrameLog`) |
| `--d3dkmt-watch` | who removes the device: the graphics kernel calls of D3D12Core and the display driver (win32u's NtGdiDdDDI* stubs, the D3DKMT thunks) are watched, and each failing call (NTSTATUS, stack; the first 4 per call and status, then counted), every D3DKMTMarkDeviceAsError (user mode giving the device up) and every device state other than active are logged; at a removal the kernel's execution, reset and page fault state of each device follow (`[d3dkmt]`). A successful call costs a jump |
| `--memory-census <file>`, `--memory-census-guards <n>` | a measurement, off by default: who reads and writes each 64 KiB block of game memory, to choose where each block lives ([physical-memory.md](physical-memory.md#memory-census)). CPU writes from write watch (the game's own commits are made with MEM_WRITE_WATCH) and, with reads, from one-shot PAGE_GUARDs on one mapped XMem page in n at a time (default 64; 0 none; the store's views, which the GPU and DirectStorage use, are never guarded); GPU reads and writes from what views, copies, bottom-of-pipe writes, memory waits, index, vertex and indirect buffers name at record time; DirectStorage writes, remaps, Maps, textures made, and texture pages that changed with no reported write. Also the DirectStorage workers: requests and the game's backlog, busy and read-wait time, zlib and BCPack (per codec) bytes and CPU time, and stored pages whose bytes repeat. Written every 30 s and at the end; `fivestar memory census <file>` prints it. The sample line gets the census's own cost (scan time, guard hits). Its PAGE_GUARDs need `--no-texture-convert-once` (the write guards use the same pages) |
| `--check-view-liveness` | before each draw, dispatch and ExecuteIndirect, every record of the descriptor tables the root signature declares is checked against the view the shim wrote or copied behind it (noted by desktop CPU handle, so a check is a lookup): a released resource (its last Release went), a UAV in an SRV/CBV range or an SRV in a UAV range, a texture view behind a buffer record. Each new (pipeline, record, reason) is logged once as `[view liveness]`, the counts go on the sample line. For device removals with a DRED page fault at VA 0 (w78, CS_UpdateParticles) (`ViewLiveness`) |
| `--snapshot-self-check <n>[,<text>...]` | compares the loader's own copies of title data with title memory, on the CPU, for one draw, dispatch or ExecuteIndirect in `n` and every one whose pipeline name holds a text. At the work: the descriptor records the window mirrors for each bound table (as far as the programs read it; counted apart, the records past that out to 1,024 and the 1,024 from each root constant that holds a record's offset), the user-data block against the list's registers, and whether root addresses and the bases of a table's first 32 buffer records have a page in the address map (only records that are buffer views with a console base: the game keeps plain data in its tables too). At the recording's submission: the same records again (other threads have filled their tables by then, so one that still differs is read stale by the GPU), the block against the dwords uploaded, the ring's distance since the recording's first block (reported past half the ring), a recording submitted again without a Reset, and addresses and indirect arguments that resolve elsewhere than at the work. For the named pipelines also the single records at the heap offsets a table's plain data holds (programs load descriptors at offsets they read from tables: the ped pixel programs their textures). The argument clamp's programs count the records they run empty (work budget, size caps) next to the recording's budget counter, with the pipeline's tag and the size asked for the first 30; a recording copies those counters to a readback slot when it closes, a gather prelude after its passes. Log: `[self-check] present P queue #Q list 0x.. op K <pipeline>: <copy>: <what>` for the first 12 findings of each kind, then `[self-check] present P: ...` with the totals per copy and pipeline of each present once it is three presents old, and the totals in the sample line. The present is the one the work was recorded in; at the work the queue is the one the list ran on last |
| `--d3d12-nan-scan <text>` | for the HDR NaN hunt: the inputs of draws, dispatches and ExecuteIndirects whose pipeline name contains the text (comma-separated texts: any of them; textures of up to 8 texels show their values, and records holding a null or released view are named) (the first 3 per pipeline every 30 s) are searched for NaN and Inf. Every record of the bound tables within the root signature's extents: a texture SRV of a float format is copied into a readback buffer in the game's list right before the work (its state there), a buffer or CBV record's console range and each root CBV are read from game memory (1 MiB, 4 KiB) once the list's submission finished: a typed buffer view in its float format, a raw or structured one and a CBV as float32 (the record then says so: integer fills such as 0xffffffff read as NaN), and a typed view of an integer or normalized format is named and not scanned (`BufferViewFormats`). Each input with NaN or Inf is logged with table, record, resource, format, count and the first value and texel (or byte offset); one line per scan counts the inputs clean and those scanned, and the records under it are the ones with NaN or Inf (with `--d3d12-nan-scan-dwords` the clean ones too, marked clean): "11 inputs scanned clean, 15 in all" is no verdict, it means 4 inputs are not finite (issue #64). Block-compressed and non-float textures are not scanned (`NanScan`, `FloatScan`) |
| `--trace-exposure <n>` | for the white picture after the opening cutscene: every n presents each one-row target the game maps (`MapReadback`, its 1x1 and 5x1 RGBA32F exposure statistics) logs the first 20 floats the game then reads (the row MapReadback's own copy brought back; nothing is added to the game's lists), as `[exposure] present N: map of 0x...`; no line means the game mapped none (the sample line's map count). The exposure passes' inputs: `--d3d12-nan-scan Exposure,avgLuminanceCompute,Tonemap`, intrusive (with it, w167 hung the GPU at `ComputeLuxCompressionInfo`) (`ExposureTrace`) |
| `--trace-views <text,...>` | CPU only, nothing added to the game's lists: the first 2 draws, dispatches and ExecuteIndirects per matching pipeline every 30 s log each record of their bound tables as `[view trace]`: a buffer record's console range (with its floats from game memory when at most 256 bytes: constants), or the desktop view noted at its handle (shape, resource, size, mips, format; a null view; a released resource; nothing noted), with the record's first 8 dwords (the console descriptor). For w170's exposure histogram (`ComputeSceneHistogramDepthWeightedCS`) measuring 2^-12 in a lit frame (`ViewTrace`) |
| `--capture-dispatch <text>[@n\|@pN[:n]],...` | captures the n-th (1st by default, counted from boot, or from present N with `@pN`) Dispatch or compute ExecuteIndirect of each compute pipeline whose name holds the text, for `fivestar shader replay` ([shader-translation.md](shader-translation.md#dispatch-replay)): while the game records it, the tables its program reads (the reach draws mirror, needs `--shader-dir`, and the root's tables) are copied from the descriptor window, and every resource they reach (the game memory of each V#, root CBV/SRV/UAV and pair of root constants holding a mapped address, through the address map in 64 KiB pages; each record's view: a texture whole, a buffer view's range) is copied into a readback buffer in the game's list right before it and, if it can be written, right after it; an ExecuteIndirect's argument records and count too. Once that submission finished, `<dir>/<pipeline>-<k>/` holds `capture.json`, `blobs/` and `program/` (the DXIL the pipeline was built from, the FSSM, the HLSL and its runtime headers). At most 768 MiB per capture; what is left out is listed under `notes`. The copies keep the game's list valid: a buffer piece or argument copy ends at its buffer's end, and a texture whose state (or COPY_SOURCE) its list's type cannot name, or whose state combines a write state with another, is left out with a note (each texture's state and flags are noted too). Before that, a copy past a buffer's end or an illegal barrier made the list's Close fail, the list never ran and every capture read back zeros (w376, w440 to w442). Each written capture logs its submission values and how many bytes are not zero |
| `--d3d12-watch-target WxH:format` | with the draw trace, the render targets of that shape (`2560x1440:10`, the lit HDR) are read back after every pass that renders into them, and after each traced dispatch, in the frame after a captured present (each pipeline's first write to a target, `--d3d12-watch-limit n` a frame, 16 by default), labelled with the pipeline: the first writer that breaks a channel shows ([d3d12x-shim.md](d3d12x-shim.md)) |
| `--dump-frame <n\|world\|world+n\|Ns>`, `--dump-frame-dir <dir>`, `--dump-frame-max <n>`, `--dump-frame-filter <text,...>`, `--dump-frame-min-width <n>` | with the draw trace, the frame after present n (`world+n`: n presents after the first present with over 1000 draws and dispatches, 300 for `world`, so a longer load does not land the dump on a loading screen; `Ns`: the first present N seconds after the loader started, for the intro, which runs on the clock) is dumped stage by stage: every render target, depth target and UAV texture at least 480 wide (`--dump-frame-min-width`; 80 takes the tiled lighting's tile masks) is read back where a pass stops writing it (the list binds other targets, moves it out of RENDER_TARGET, UNORDERED_ACCESS or DEPTH_WRITE, or closes), once per target and pass, the pass being the pipeline whose draw last wrote the target (a UAV texture: the last pipeline the list ran; with the filter, only passes whose pipeline name holds one of the texts), as `NNN-pass-WxH-fmtF.png` in `frame-<n>` or the given folder, 160 PNGs at most. A target whose texels hash as at its previous readback is logged `unchanged` and not written. When the 512 MB of readback buffers run out, that frame takes nothing more and the next frames go on, in batches, from the targets and passes not taken yet (the world barely changes between them). Floats (R11G11B10 too) go through a fixed exposure (x/(1+x), gamma 2.2), signed data (SNORM, floats within -1..1) is mapped to 0..1, NaN is magenta, depth is log-scaled (near bright, the reverse-Z sky black) with its commonest values and their share logged (a material-class depth holds a few steps), a depth-stencil target's stencil plane goes beside it as `-stencil.png` with its value histogram, integer formats are raw bytes; an unsigned float target also gets `-auto.png`, exposed so its mean colour is mid grey; the log line of each gives per-channel min/max/mean and NaN. A UAV texture never moved out of UNORDERED_ACCESS is not seen. World after the cutscene at 1920x1080: about present 2000-2200. One dump per boot: a second `--dump-frame` does not add one (the later value replaces the earlier) |
| `--watch-hang` | logs the game's main state, loading-screen flags and watchdog handler as they change, and every thread's stack while the heartbeat its 30 s hang watchdog checks stands still, with the event or semaphore each blocked thread waits on, its creator and its last signal ([debugging.md](#hang-watchdog)). It routes the game's waits, signals and event creation through shims that scan the stack for the game's caller (thousands a second in the world), so leave it out of frame-time runs |
| `--no-draws` | every pipeline is a stand-in that never builds: no program is translated or compiled (nor made ahead from the journal, nor the journal written) and every draw and dispatch of the game is skipped, with a black picture. The game runs as before otherwise, so the frame log's frame time is the game's own CPU and our shims outside the draws: the floor no GPU work can lower, to rank the remaining speed items. After Kelvaroq's 0061 `VICTORY_NO_DRAWS` (facts only), which Cold Project VI measured at 42-53 ms a frame |
| `--trace-pool-stores` | programs made on demand (their own cache identity) log their global stores and atomics into the transient pool and the game heap region of its block records, and their buffer stores and atomics through the pool's views, to a ring in the GPU-memory window; transient reports list the entries that hit the block, and stores outside the pool are logged as they appear ([debugging.md](#transient-pool-watch)) |
| `--sample-threads <s>` | with `--run`: every s seconds the calls per shim, stub and GDK slot since the last sample, DirectStorage, pipeline (queued builds, DXIL held), present and GameInput counters, memory (private commit, managed heap, XMem allocations, physical pages; the machine's free physical memory and commit; the GPU's local and system segment groups: usage, budget, available for reservation and reservation), and every thread's stack (below) |
| `--profile-threads` | with `--sample-threads`: also the main image's busiest functions on running threads (400 rounds of every thread per sample, several seconds in which the game runs slower: frame times then are not the game's); the running samples by place (`game` code, `ours: managed`, `ours: <dll>` for a module our code called, else the module), over all threads and over game threads, and the 16 busiest threads with the share of rounds that found them running. A thread runs unless its innermost frame is a waiting system call, so kernel time (VirtualQuery's page-table walk, for one) counts |
| `--profile-managed <start>[:<seconds>]` | with `--run`: from `<start>` seconds into the run, the runtime's sampler records every managed thread's stack once a millisecond for `<seconds>` (20), an EventPipe session the loader opens on itself (the diagnostics IPC dotnet-trace uses, no tool needed), into `<log>.managed.nettrace` with a `.threads.tsv` of each thread's class (`game`: started in the game's image; `build`: program and pipeline workers; `queue`: queue, fence and DirectStorage threads; `loader`, `runtime`, `other`). `fivestar profile summary <trace> [--top <n>]` prints per class the samples in and outside managed code and the top 30 methods by exclusive and inclusive samples; a game thread's managed samples are time in our shims. The session also takes the runtime's allocation ticks (an event with its stack about every 100 KB a thread allocates), and the summary adds per class the sampled bytes by type, by allocating method (the innermost frame outside System.* and Microsoft.*) and by method on the stack: where the managed heap's per-frame allocation comes from (w121: 57 MB a frame, GC pauses of up to 73 ms). Sampling stops the managed threads briefly each millisecond, so keep the window short |
| `--cpu-sample <ms>[:<s>]` | with `--run`: where the game's threads spend a frame (issue #39). Every `<ms>` a snapshot of up to 8 game threads in turn (threads that started in a mapped image, and `mapped main`), every `<s>` seconds (10) a table over all game threads and for the 12 busiest: `game` (`fn 0xRVA`, the exe's .pdata function, for the IDA database), `ours` (`Shim in Method (call)`: the loader method the game called and the one running in it, named from the loader assembly's methods by their current code (a method inlined, not compiled yet or running on-stack-replaced code goes unnamed); the call is an import as `module!symbol`, a COM method as `[reg+0xNN] from fn 0xRVA` or `call from fn 0xRVA`; with the loader wait it is in and `-> dll!Export` for a DLL our code called). The walk goes on through JIT frames to the game's return address; only a frame without unwind data falls back to scanning the stack, which can meet a stale return address, `system` (`dll!Export` the game called), `blocked` (the wait call and where: `NtWaitForSingleObject from fn 0xRVA`, or `... in ours: <import>: <loader wait>`) and `unread`; a thread whose last sample was blocked and which has run no cycles since (QueryThreadCycleTime) counts that sample again without a snapshot, so `--cpu-sample 5` costs a few percent of one core; the sampler's own share of a core is in each table's first line (below) |
| `--watch-movies` | logs the game's Bink movies four times a second from its movie table (`GameMovieWatch`; slots of 2368 bytes at 0x149165b98, the active ones listed at 0x14ab42e20): each movie's handle, state (9 plays), stopped, loop and synced flags, end frame, size, frame count and rate when any of them changes, its frame (BINK FrameNum and LastFrameNum, the frame an outside clock asks for when synced) every 5 s while it moves, and the frame it left the list at. Game memory is read only |
| `--probe-pipeline <text,...>` | mesh, pixel and compute programs whose name holds one of the texts are made with probe code under a name of their own (other programs stay warm): per mesh group the output counts, culled primitives, vertex 0's position, per pixel or compute wave (its first lane) the pixel or group and the colour returned, and for both the load sites that failed their range check or read an unmapped page or a null record, the values loaded and the window records read, summed up at each captured present (needs `--capture-presents`; [d3d12x-shim.md](d3d12x-shim.md)) |
| `--census-passes <text,...>` | with the draw trace: every census also lists every pipeline-target pair whose pipeline or target description holds one of the texts (`TL_PS,TiledLighting,format 10`), however few its draws, with a skipped stand-in's build state (built since, waiting for its programs, still building, released) |
| `--hold-passes <consumer=producer|...;...>` | the draws and dispatches of pipelines whose name holds the consumer text are skipped, their targets kept as they are, while a producer's work was skipped (a stand-in or a failed pipeline) in this frame or has not run yet: `ApplyCombinedDeferred=ReconstructRaymarch|SortRayTiles|Gather` keeps the fog apply from multiplying the lit HDR by inputs nobody wrote (VIctory #2045) |
| `--check-null-addresses` | debug: at record time, a root view (the user-data ring, the argument clamp's views) below 64 KiB, an ExecuteIndirect whose argument or count buffer is missing or read past its end, a bottom-of-pipe write below 64 KiB and a buffer copy with a side missing or past its end are logged (the first 8 of each kind, with list and pipeline) and dropped; names the operation behind a page fault at GPU VA 0, which DRED does not. Always, not only with the flag: an index or vertex buffer view is cut to the desktop buffer its console address lands in (past it the GPU reads unmapped memory), and the game's command signatures carry no addresses (draw, indexed draw, dispatch, mesh and the Xbox dispatch, one argument each), so ExecuteIndirect arguments hold none to translate. An empty DRED page-fault output (address 0, no allocations) is reported as no fault, not as a fault at VA 0 |

## Running the executable

`--run` runs the main executable after loading: its TLS callbacks already ran when its TLS host loaded, then the
entry point (the CRT startup, the static initializers, then `main`) runs on a thread with the image's
`SizeOfStackReserve`. Before anything is loaded it turns on two diagnostics:

- **Call trace.** Imports bound to a shim or an unresolved stub go through a thunk that adds the import's id to a
  256-entry ring (`lock xadd`, only r10 and r11 touched) and jumps on.
- **Fault reporter.** A first vectored exception handler. For a hardware exception (NTSTATUS severity error, not a
  customer code) or a breakpoint whose first 12 stack frames include a mapped image, it logs the code (and the access
  and address of an access violation), the image RVA, the `.pdata` function around it, 16 code bytes, the registers, the 48 bytes around each register that points at readable memory with its allocation (a pointer read from overwritten memory shows what overwrote it),
  the stack and the last 24 traced calls; after 3 such records one line per fault, at most 64. It always continues the
  search, so the game's own handlers still run. Its native entry skips threads without a TLS array (exiting ones):
  managed code cannot run there. Faults it cannot see (inside coreclr or the heap manager) need `fivestar-dbg`
  ([debugging.md](debugging.md)).
- **AMD-only instructions.** Before it reports, the handler emulates an illegal-instruction fault at SSE4a, CLZERO,
  MONITORX/MWAITX or CLWB, which a CPU without them (Intel) raises, and continues the thread ([cpu.md](cpu.md)). The
  loader logs at start which of them the host lacks; `--cpu intel` reports all four missing and runs the emulation
  self-test through the handler.

`--run-timeout <s>` suspends the main thread if the entry point has not returned after s seconds, logs the same
record for it and ends the process with code 3 (TerminateProcess, no cleanup: the game's threads still use the shims,
and disposing the swap chain under the presenting thread crashed in dxgi). `--trace-system` also traces imports bound to System32 (the ring then covers far\nless time). Run boots in a child process: the CRT ends the process through `exit`.

**Thread sampler.** `--sample-threads` takes a snapshot of each other thread in turn (`ThreadSnapshot`: a generated native routine
suspends it, reads its context, copies its stack and resumes it without returning to managed code, so a garbage
collection never waits on a suspended thread; holding it across our own P/Invokes froze a whole run once), then
unwinds the copy through `.pdata`; the hang watch reads its fence-wait registers the same way. The routine runs on a worker and a snapshot that does not come back in 250 ms is skipped (`[sample] stack capture stuck on thread N`), its worker, handle and buffers abandoned, so the sampler and the hang watch go on (w83's stopped for good in one capture); the copy is skipped when rsp lies below the stack's committed limit (a stack the game switched to), which could fault the thread suspended.
The calling thread is
never captured: suspending itself, it would never resume.
The walk stops at the first address outside a module (JIT code). `--cpu-sample` uses the same snapshot (64 KiB of
stack at most) and, when the walk ends in managed code, scans the copy above it for the first return address into a
mapped image with a call before it: the game's call into our shim, named from its IAT slot (the call-trace thunk or
the bound address). A sample is `blocked` when its innermost frame is a waiting system call (the stubs
`--profile-threads` uses), so the bucket is the wait itself rather than the OS's wait reason; samples are kept as
addresses and named once per report. Threads with the same stack are grouped;
mapped frames print as `image+0xrva (fn 0xstart)`. The call counts come from the call-trace thunks, which also count
calls (`lock inc`) and, under `--run`, wrap the GDK thunk-ABI slots. `OutputDebugString{A,W}` from mapped code is
logged as `[debug]` (first 4096 messages).

## What the game's hang watchdog checks


The game starts a watchdog thread early in its startup (thread function RVA 0x2215a60). Every second it sleeps
1000 ms and reads `QueryPerformanceCounter`; a global heartbeat timestamp, set by the game's main loops, must change
at least once in 30 rounds. If it does not, the watchdog calls an optional crash callback and writes to address 0: an
access violation at **RVA 0x2215c35** (0x2215da9 in its second loop variant). It is a hang detector, not a protection:

| Condition | Effect |
|---|---|
| one round took more than 2 s (the process was suspended, a debugger stopped it) | the count restarts |
| a game event pauses it, another resumes it | no check while paused |
| the game has open "long operation" scopes | each scope's start time is checked against 300 s instead (behind a game setting) |

So everything the game's startup waits on, up to its first heartbeat, has about 30 s in total, however slow the PC.
A shim must not spend long on the game's threads during startup. The program index of `--shader-dir` (25 884
programs in the dump) is the known case: device creation used to open every program, which under file-system load
(other processes reading the folders, on-access scanning) took over 30 s. The loader now starts the index on a worker
thread when it reads the command line, waits for it before running the entry point, and `ProgramIndex` saves it in
the folder as `programs.fspx` (name, stage and hash prefix per program, stamped with every program's name, length and
write time), so later loads open one file.
