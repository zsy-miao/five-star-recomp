# Debugging

Four tools find faults. Each one sees a different set of them.

| Tool | Sees | Use it for |
|---|---|---|
| The loader's fault reporter (`fivestar-loader --run`, [below](#running-the-executable)) | hardware exceptions whose first 12 frames include a mapped image, from inside the process: image RVA, `.pdata` function, code bytes, registers, the last traced shim calls | faults in game code. It is the first thing to read. |
| `fivestar-dbg` (`src/FiveStar.Debugger`) | every exception in the process, from outside it, at first and second chance: module loads, debug output, symbolised stacks, minidumps, the page heap | faults inside coreclr, ntdll's heap manager, a driver or the fault reporter itself, heap corruption, and crashes that leave no log |
| `--d3d12-debug`, `--d3d12-gpu-validation` ([diagnostics](d3d12x-diagnostics.md#debug-layer)) | D3D12 API misuse and GPU faults: debug-layer messages and the DRED report after a device removal | `DXGI_ERROR_DEVICE_REMOVED`, hangs on the GPU, wrong descriptors or barriers |
| `--aftermath [dir]` ([below](#aftermath)) | GPU faults on NVIDIA as the driver saw them: faulting GPU address and resource, the shaders running, event markers | a removal DRED and the debug layer say nothing about |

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
unwinds the copy through `.pdata`; the hang watch reads its fence-wait registers the same way. The routine runs on a worker and a snapshot that does not come back in 250 ms is skipped (`[sample] stack capture stuck on thread N`), its worker, handle and buffers abandoned, so the sampler and the hang watch go on; the copy is skipped when rsp lies below the stack's committed limit (a stack the game switched to), which could fault the thread suspended.
The calling thread is
never captured: suspending itself, it would never resume. Each part of the counter line and each step of a sample is
guarded (`GuardedSummaries`): a part that throws, its counters being written by the game's threads meanwhile, is logged
once (`ERROR [sample] <part> threw`) and reads `<part> failed` in the line; the sampler never ends the game.
The walk stops at the first address outside a module (JIT code). `--cpu-sample` uses the same snapshot (64 KiB of
stack at most) and, when the walk ends in managed code, scans the copy above it for the first return address into a
mapped image with a call before it: the game's call into our shim, named from its IAT slot (the call-trace thunk or
the bound address). A sample is `blocked` when its innermost frame is a waiting system call (the stubs
`--profile-threads` uses), so the bucket is the wait itself rather than the OS's wait reason; samples are kept as
addresses and named once per report. Threads with the same stack are grouped;
mapped frames print as `image+0xrva (fn 0xstart)`. The call counts come from the call-trace thunks, which also count
calls (`lock inc`) and, under `--run`, wrap the GDK thunk-ABI slots. `OutputDebugString{A,W}` from mapped code is
logged as `[debug]` (first 4096 messages).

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
queue as last seen ([queue progress](d3d12x-diagnostics.md#queue-progress)). Root CBV, SRV and UAV addresses (list slots 41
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
fence), XAsyncGetStatus, XTaskQueueDispatch and storage reads. In one boot the main thread sat in a compile-host request that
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

### What the game's watchdog checks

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
UINT64_MAX, a present failing with a removal code, the debug layer's removal event) new submissions are dropped and, 3 s later, after the removal reports are written, the process ends. After one removal the game went on until commit about 106 GB; on a 16 GB machine that is a swap storm.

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
| Device creation | `GFSDK_Aftermath_DX12_Initialize` with flags 0 by default; `--aftermath-markers` adds markers and call stacks (0x40000001), `--aftermath-resources` resource tracking (0x2, names the resource at a page fault), `--aftermath-shader-info` shader debug info (0x8). Shader debug info and resource tracking took one boot from about 28 to 45 GB working set by present 937 (84,000 pipelines). The D3D12 debug layer makes it fail (`FAIL_D3DDebugLayerNotCompatible`): dumps still come, without those |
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

## Stability report

Every fault of the picture found so far had one shape: the port read or wrote title data at another time, or through
another copy, than the console. The stability report counts each known way that can happen. A row is a count that
stays 0 while its invariant holds; a hard row above 0 fails a boot. `StabilityReport` holds the rows and
`StabilitySources` reads each from the counter its owner keeps, so a new counter gets its row there with one line.

| # | Invariant | Rows | Hard |
|---|---|---|---|
| I1 | no memory wait is released unmet, dropped or timed out (a reader would run before its writer) | released unmet past a present, after the present hold, by the throttle, for a CPU block, for the present recorder, by the timeout; not waited for: unreadable, not kept | yes |
| I2 | every copy of title data is as title memory holds it when the GPU reads it | table records, user data, ring distance, recycled descriptors (counted by the self-check); information: constants refreshed at a submission | no |
| I3 | no indirect record is emptied by the argument clamp | emptied by the budget (hard), by a size cap (counted by the self-check) | budget |
| I4 | no title page keeps a protection the game did not ask for | read-only without a bit (hard): a sweep of the guards' range, every 10 s at most, for 64 KiB pages mapped read-write that are read-only now with their guard bit clear (views the game mapped read-only are left out); guard hits lost; information: guard hits on a page without its bit (also a page disarmed since the write), pages the system refused to protect (counted with `--texture-convert-once`) | sweep |
| I5 | every call the game makes is implemented | D3D12.X slots (hard), other stubs, each with the most called; root arguments dropped (hard), draws under a sample mask not honoured (`--draw-all-quad-masks`); information: draws under a sample mask, left out by their mask | slots, arguments |
| I6 | no completion is visible to the game before the GPU finished the work | cpu timestamps, bottom-of-pipe writes to an unknown address, dropped | yes |
| I7 | a resolved address names the same frame when its reader runs | remaps under buffers, held frames mapped again, cover misses, resolved elsewhere at submission (the last by the self-check) | no |
| I8 | no ring of ours is reused before the GPU passed its last reader | reused early (hard), upload allocations refused, submissions dropped unproven | reuse |
| I9 | the work the game recorded runs | draws and dispatches skipped for a stand-in, after a skipped one of their list, writes of lost lists landed from the CPU | no |
| I10 | the picture is still where the scene is | the frame metric of `fivestar stability` | yes |

The self-check ([d3d12x-shim.md](d3d12x-shim.md)) runs under `--stability-gate` on one draw, dispatch or
ExecuteIndirect in 64 and only counts; `--snapshot-self-check <n>` sets another rate and logs each finding,
`--no-snapshot-self-check` keeps it off under the gate. Its rows are not counted (`-`) while it is off. It is not
on in every boot because its frame-time cost has not been measured.

The report shows in three places:

- the sample line (`--sample-threads`) has one part, `stability: I1 0 I2 - I4 0 I5 14471! I7 0 I9 470461`: per
  invariant the sum of its rows, `-` while nothing counts them, `!` when a hard row is above 0. Information rows
  say how much happened, not that something went wrong: they are in the block and the file, not in these sums;
- every boot started with `--run` ends with a block, next to the line that names the called stubs, at a normal end
  and at a timed-out or requested one:

```
[stability] I1 waits: released unmet past a present 0, after the present hold 0, by the throttle 0, ...
[stability] I5 unbound calls: D3D12.X slots 14471 (d3d12_xs.dll!Device.X::Slot71 x14471), other stubs 0
[stability] => FAIL: I5 D3D12.X slots 14471
```

- with `--capture-dir`, the same rows are written to `stability.json` in that folder at every sample line
  (`"ended": false`) and at the end (`"ended": true`), so a boot that died leaves a file that says so.

`--stability-gate` turns a hard row above 0 into exit code 4 for a boot that otherwise ended as asked (0 or 3).

### The gate

`fivestar stability <capture-dir>` turns one boot's capture folder into pass or fail. Exit code 0 needs both parts
to pass; 1 otherwise.

- **Rows.** A hard row of the folder's `stability.json` above 0 fails, and so does a file that says the boot did not
  reach its end. A folder without the file (a boot of an older build) has its rows not checked.
- **Frames (I10).** The `present-N.png` files are grouped into runs of consecutive presents
  (`--script-capture-run`; a run shorter than 8 is left out). Two frames are compared in 24-pixel blocks by the mean
  absolute difference per colour channel; a block above 12 is hot. In a run of a still scene each frame is compared
  with the one before it, from the fifth frame on: the first readbacks of a run each wait for the presenting queue to
  go idle, which takes the GPU's lag away and makes the picture jump once. A pair with more than 250 hot blocks (of
  3,600 at 1920x1080) fails.
- **One frame only (I10).** In the same runs each frame is also held against both its neighbours: a block scores the
  smaller of its differences to the frame before and the frame after, less the difference of those two to each
  other. Motion carries on and scores low; a band or an object that is wrong for one present scores its full
  difference, however few blocks it covers. A frame whose worst block is above 74 fails. The mask does not apply here:
  a part that moves can still drop out for one frame.

| Option | Meaning |
|---|---|
| `--allow <I5,...>` | invariants whose hard rows are printed but do not fail: a known fault that is not fixed yet |
| `--mask <file>` | rectangles left out of the comparison, one a line as `x y width height` in pixels, `#` starts a comment: what moves while the scene is still |
| `--baseline <dir>` | the capture folder of an accepted boot. The runs whose scene moves are compared with the same run of that folder, frame by frame: each frame against the baseline frame at its place in the run, or the one within `--window` places (4) that differs least, since two boots do not reach a scene at the same present. A frame with more than `--max-hot-moving` hot blocks fails |
| `--moving <n,...>` | the runs whose scene moves (1 is the first). Default: every run when there is a baseline, none without. Without a baseline a moving run is not checked |
| `--block <n>`, `--hot <n>`, `--max-hot <n>`, `--skip <n>`, `--min-run <n>` | the block size (24), the hot threshold (12), the hot blocks a pair may have (250), the frames left out at the start of a run (4), the shortest run compared (8) |
| `--max-one-frame <n>` | the worst one-frame block score a frame may have (74) |
| `--pairs` | print every compared pair: its hot blocks and its worst block with its position |

The thresholds come from three boots at the Move around prompt, where hair, cloth and the people in the yard move:
two good ones had at most 163 hot blocks in a pair, the one with the flickering picture (a clamp fault) had more than
250 in 33 of its 35 pairs and up to 2,190. The one-frame limit comes from six boots at the same prompt: four scored
22 to 24, one 68.3 (sunlight on a bench in the yard gone for one frame, let through), and the one with a band across
the head for one frame 79.8 and 99.9.

### Regression run

`docs/stability-run.ps1` is one boot that ends in the gate's verdict:

```
docs\stability-run.ps1 -Game <exe> -Saves <prologue save folder> -Out <new folder> [-Baseline <captures folder>]
    [-Screens <file>] [-Arguments <more loader options>] [-Allow <I5,...>] [-Accept]
```

It copies the save folder (a save at the start of the prologue), boots with
[stability-run.input](stability-run.input), `--script-capture-run 40`, `--stability-gate` and `--output 1920x1080`,
and runs `fivestar stability` over the captures with [stability-run.mask](stability-run.mask). The input script
captures two runs of 40 presents:

| Run | When | Compared |
|---|---|---|
| 1 | 75 s after the start screen, in the opening cutscene | with the baseline's run 1 (the scene moves); not at all without a baseline |
| 2 | 2 s after the Move around prompt shows | frame to frame |

`-Out` holds the boot's log (`boot.log`), its save copy and `captures\` (the frames and `stability.json`).
A baseline is the `captures` folder of a run that was looked at and found right: `-Accept` copies a passing run's
captures to `-Baseline`. Keep one per build of the game and per set of loader options, outside the repository (the
frames are the game's pictures). A change is judged against the baseline of the commit it started from.

A capture run idles the presenting queue at every present, which changes the timing of the frames it reads back.
Faults that depend on timing can hide or show because of it, so a boot with single captures (`--capture-presents`)
stays part of checking a change.

### The same cutscene moment in two boots

A cutscene run captured at a wall-clock time shows a different moment in every boot that runs at another frame rate,
so a baseline comparison of run 1 only holds between boots of about the same speed. `--fixed-frame-clock` (a test
tool, build 1.0.2.1) makes the title's frame clock step exactly 1/30 s per game frame: its two counter reads in the
clock update and the timers' own read take a virtual count (`Mods/FixedFrameClock`). The sample line gives how far the
game's clock runs behind real time. Measured with two boots of one build (450 presents each through the opening
cutscene):

| What | Follows the fixed clock |
|---|---|
| The camera and the cutscene's characters within a shot | yes: after aligning each shot, frames match (median difference 0.001 to 0.7 of 255) |
| Where a shot starts | no: the offset between the boots moved from 19 to 33 presents over the run, in jumps at cuts (they likely follow the audio) |
| Audio, streaming, the hang watchdog, the loader | no: they keep real time; the game's clock fell 100 s behind in a 150 s boot |
| Ambient people and traffic (the street, what passes a lit window) | no: they differ between the boots |

So two boots can be compared frame by frame within a shot, aligned per shot; content made by ambient traffic is not
the same in both.

## Which option for which question

Loader options that add diagnostics; all are off by default. "Cost" says what the option does to the run.

| Question | Option | What it logs | Cost |
|---|---|---|---|
| Where does the CPU side of a frame go? | `--frame-log <n>` | `[frame] present N`: game time (our submit path, texture refresh, waits for a list's previous run, depth-twin preludes, descriptor mirroring, GC pauses) and present time, for every n-th frame and every frame over 250 ms | none |
| Where does the GPU time go? | `--gpu-timings`, `--gpu-timings-pipelines` | per queue the busy time per frame and the top passes; a pass is a run of work between render-target changes, named by its first pipeline; the loader's own passes are `loader:<what>`, and its own lists (texture uploads #101 and #102, Map readbacks #103, depth-twin preludes #104) are passes on queues of their own; with `-pipelines` a timestamp at every pipeline change. Each line ends with the recordings that got no timings; a boot that had any ends with the warning `[gpu] timings incomplete`, and its times are lower bounds (the missing work reads as idle time) | a timestamp query per pass |
| What does the frame wait on, link by link? | `--frame-timeline <file>[@<present>|@screen:<name>[:<frames>]]` (present 1500, or 30 presents after the input script matched the screen; 10 frames) | a trace-event file for Perfetto or chrome://tracing: per desktop queue every timed pass (named by its first pipeline, with its draw and dispatch count; "(memory wait)" is the queue between two segments), every queue wait and signal as it is enqueued (ours and the game's), watched memory waits from enqueue to release; per thread of ours our blocks (ExecuteCommandLists, texture refresh, heap and table mirroring, CPU blocks on fences, frame pacer, memory waits at present, present throttle, Presenter.Present, PresentX, WaitFrameEvent, the input script's screen sample). Keep captures and pending input-script screens out of the window: they wait for the GPU (a screen sample took 180 to 350 ms a frame) | `--gpu-timings` timestamps; events in a ring, written after the window |
| Is it the dispatch or what comes after it? | `--gpu-timings-each <text>` | each dispatch of the pipelines whose name holds the text is a timed pass of its own, and what the list records after it up to its next work a "(between)" pass (barriers, copies, binds) | two timestamps per such dispatch |
| What is the frame without any GPU work? | `--no-draws` | nothing new: every pipeline stays a stand-in, the picture is black, and the frame log shows the game's own CPU and our shims | no picture |
| Which game or loader code is hot? | `--cpu-sample <ms>[:<s>]` | every s seconds a table of where up to 8 game threads were: `game` (`fn 0xRVA`), `ours` (shim and method), system DLLs, blocked waits | a suspend per sample |
| Which managed code is hot? | `--profile-managed <start>[:<s>]` | `<log>.managed.nettrace` (an EventPipe session on itself) and a `.threads.tsv`; `fivestar profile summary <trace>` prints methods per thread class and allocation ticks | small |
| What do the threads do now and then? | `--sample-threads <s>`, `--profile-threads` | calls per shim, the counters of every subsystem, memory, every thread's stack; with `--profile-threads` the busiest functions | the profile burst slows the game for seconds |
| Which operation does a stalled queue hang in? | `--d3d12-breadcrumbs` | a marker before every draw and dispatch; a stall names the kind, counts, pipeline and root-table offsets ([diagnostics](d3d12x-diagnostics.md#queue-progress)) | a marker per operation |
| Who removed the device? | `--d3dkmt-watch`, `--d3d12-dred`, `--aftermath` | `[d3dkmt]` failing graphics kernel calls and device states; DRED's breadcrumbs and page fault; Aftermath dumps ([below](#aftermath)) | a jump per kernel call; Aftermath as chosen |
| What did one frame's passes draw? | `--dump-frame <n\|world[+n]\|Ns>` | every target and UAV texture at least 480 wide as a PNG where a pass stops writing it, named by order and pass (HDR exposed, normals and depth mapped) | readback memory for one frame |
| Which pass breaks one target? | `--d3d12-watch-target WxH:format` | the targets of that shape read back after every pass that renders into them, in the frame after a captured present | 16 readbacks a frame |
| What does a present look like in PIX? | `--pix-capture <n,...>` | `<dir>\present-N.wpix` from present N-1 to N; needs PIX installed | one captured frame each |
| What does one compute dispatch read and write? | `--capture-dispatch <text>[@n\|@pN[:n]]` | the dispatch with its tables and every resource they reach, for `fivestar shader replay` ([shader-commands.md](shader-commands.md#dispatch-replay)) | copies around one dispatch |
| What do a program's loads and outputs hold? | `--probe-pipeline <text,...>` | per mesh group the output counts and vertex 0; per pixel or compute wave the result; failed range checks, unmapped pages and null records, summed at captured presents | those programs are made anew |
| Which inputs hold NaN or Inf? | `--d3d12-nan-scan <text>`, `--d3d12-nan-scan-dwords <o>:<n>` | the float textures, buffers and constant buffers of matching draws, searched after the list finished | readbacks; can stall the GPU |
| What do the table records of a draw resolve to? | `--trace-views <text,...>` | `[view trace]`: each record's console range or desktop view | none on the GPU |
| Which views waited for their memory, and who read them meanwhile? | `--trace-views <text,...>` (a text no pipeline has traces no draw) | `[deferred view] #n`: each view left null past `--unmapped-view-budget`, its page mapped, its write, and the pipelines that read it while null ([GPU resources](gpu-resources.md)) | a lookup per marked record per draw |
| Are our copies of title data current? | `--snapshot-self-check <n>[,<text>...]` | mirrored descriptor records, user-data blocks and resolved addresses compared with title memory at the work and at submission; the indirect records the clamp ran empty | CPU compares for one work in n |
| Do the bound views still exist? | `--check-view-liveness` | `[view liveness]`: released resources, a UAV in an SRV range, a texture view behind a buffer record | a lookup per record per draw |
| Which operation reaches GPU address 0? | `--check-null-addresses` | the first 8 of each kind of root view, indirect buffer, bottom-of-pipe write or copy that would reach a null address or read past its buffer; they are dropped | none |
| What does the game read from its exposure targets? | `--trace-exposure <n>` | `[exposure] present N`: the first floats of each one-row target it maps | none |
| Who reads and writes which game memory? | `--memory-census <file>`, `--memory-census-guards <n>` | per 64 KiB block the CPU, GPU and DirectStorage reads and writes ([physical-memory.md](physical-memory.md#memory-census)) | one guarded page in n |
| Why does the game think it hangs? | `--watch-hang` | the game's main state, loading-screen flags and heartbeat; every thread's stack while the heartbeat stands still ([above](#hang-watchdog)) | waits go through shims: not for frame-time runs |
| What do the Bink movies do? | `--watch-movies` | each movie's state as it changes and its frame every 5 s | none |
| Is the transient pool intact? | `--watch-transient`, `--trace-pool-stores` | the first corrupted node list; programs' stores into the pool ([above](#transient-pool-watch)) | traced programs are made anew |

## Unknown

- Aftermath: the summary's struct offsets are those of SDK 2026.3 (API version 0x21B); a release that reorders them
  garbles that log line, not the dump.
- Whether ntdll keeps honouring `PEB.NtGlobalFlag` set at the create-process event in later Windows releases (checked
  on Windows 11 build 26200).
