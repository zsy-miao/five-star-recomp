# Physical memory

The console lets a title own 64 KiB physical pages and map them into address space it reserved (`xmem.dll`). The
loader reproduces this with Windows placeholders and pagefile-backed sections, so a page mapped at two addresses is
one page and a remapped page keeps its contents; the GPU reaches the same pages through heaps opened over those
sections. Code: `src/FiveStar.Loader/Shims/XMem*.cs`, `src/FiveStar.Loader/Memory`.

```mermaid
flowchart LR
  alloc["XMemAllocatePhysicalPages"] --> sec[("64 MiB pagefile sections<br/>XMemPageStore")]
  res["XMemVirtualAlloc<br/>MEM_64K_PAGES"] --> ph["placeholder range"]
  map["XMemMapPhysicalPages"] --> ph
  ph -->|"split 64 KiB, MapViewOfFile3"| view["view of the page's section<br/>at the game's address"]
  sec --> view
  sec -->|"OpenExistingHeapFromAddress"| heap["section heaps<br/>1 GiB windows"]
  heap --> buf["placed buffers,<br/>address map views"] --> gpu["desktop GPU"]
```

| Section | Covers |
|---|---|
| [Signatures](#signatures), [flags](#flags-seen-in-the-executable) | what the game calls and passes |
| [Mapping](#mapping) | how pages, reservations and aliases are made |
| [The streaming pool](#the-streaming-pool) | the 6.1 GiB pool, DirectStorage page lists, queue remaps |
| [GPU visibility](#gpu-visibility) | section heaps, the budget, what system memory costs the GPU |
| [Memory census](#memory-census) | who reads and writes each 64 KiB block |
| [Homes by attribute](#homes-by-attribute) | where each class of memory should live |

## Signatures

Source: **GDK** is the public GDK reference, **winnt.h** the Windows SDK header, **call sites** the game executable.

| Function | Signature | Source |
|---|---|---|
| `XMemVirtualAlloc` | `PVOID (PVOID address, SIZE_T size, DWORD allocationType, uint64 xmemFlags, DWORD protect)` | GDK overview: VirtualAlloc's parameters plus an XMem flags field; order and widths from 23 call sites |
| `XMemAllocatePhysicalPages` | `BOOL (DWORD flags, ULONG_PTR* count, ULONG_PTR* frames)`; `*count` returns the number allocated | call sites (the game frees and fails when `*count` comes back short) |
| `XMemFreePhysicalPages` | `BOOL (ULONG_PTR count, ULONG_PTR* frames)` | call sites |
| `XMemMapPhysicalPages` | `PVOID (PVOID address, ULONG_PTR count, PULONG_PTR frames)`; NULL on failure; a NULL array unmaps and keeps the reservation; mapped pages are replaced | GDK |
| `XMemMapPhysicalPagesScatter` | `BOOL (PVOID* addresses, ULONG_PTR count, PULONG_PTR frames)`; a NULL array unmaps all, a 0 entry unmaps one | GDK; the game breaks into the debugger on FALSE |
| `XMemGetWorkingSetStatistics` | `BOOL (DWORD workingSetFlags, XMEM_WORKING_SET_STATISTICS* statistics)` | GDK |

Frame array entries count 4 KiB frames: the game turns one into a page index with bits 4..35 and stores indices in
21-bit fields, so the loader hands out multiples of 16, never 0, below 2^25.

**Working set statistics.** The structure is 0x78 bytes. One caller (flags 0x20000001) compares qword 0 minus qword
1 with 100 MiB: total and used. The loader writes total = resident set + free physical memory, used = resident set,
the rest zero. The other caller (flags 0x2000000A, only when `XMemIsToolsMemAvailable` returns non-zero) reads
qwords 2 and 3 and dwords +0x48 and +0x4C.

## Flags seen in the executable

`allocationType` and `protect` bits are named in winnt.h: MEM_64K_PAGES is MEM_LARGE_PAGES | MEM_PHYSICAL
(0x20400000); PAGE_GRAPHICS_NOACCESS 0x800, _READONLY 0x1000, _READWRITE 0x2000, _EXECUTE_READ 0x8000, _COHERENT
0x20000 and _NOCACHE 0x40000 are the GPU's view; PAGE_WRITECOMBINE is 0x400. `xmemFlags` and the page-allocation
`flags` are not public.

| Site | allocationType | xmemFlags | protect | Then |
|---|---|---|---|---|
| 0x141E86400 | 0x42000 MEM_RESERVE \| MEM_RESERVE_PLACEHOLDER | 0x7 | 0x1 | splits it with `VirtualFree(MEM_RELEASE \| MEM_PRESERVE_PLACEHOLDER)` into five pieces |
| same | 0x20406000 MEM_RESERVE \| MEM_REPLACE_PLACEHOLDER \| MEM_64K_PAGES | 0x27 | 0x1004, 0x1404, 0x8404, 0x2404, 0x2004 | allocates pages (flags 0x280) and maps each piece |
| 0x141E6C110 | 0x20402000 MEM_RESERVE \| MEM_64K_PAGES | 0x21, 0x3, 0x23 | 0x4, 0x801, 0x2004 | pages with flags 0x380; the 0x21 range is filled by `XMemMapPhysicalPagesScatter` at 0x140F2CB60 |
| 0x141E1CFE0 | 0x20402000 | 0x21, 0x3 | 0x4, 0x801 | as 0x141E6C110 |
| 0x141D6E600, 0x145BA6C10 | 0x20403000 MEM_RESERVE \| MEM_COMMIT \| MEM_64K_PAGES | 0x181 | 0x4 | used directly |
| 0x142478640 | 0x20401000 MEM_COMMIT \| MEM_64K_PAGES, address 0 | 0x283 | 0x42404 | used directly |
| 0x14193E1A0, 0x141E1D168..0x141E1D4BD | 0x20003000 MEM_RESERVE \| MEM_COMMIT \| MEM_LARGE_PAGES | 0x283, 0x183 | 0x2004, 0x2404, 0x22004 | used directly |

## Mapping

| Part | Rule |
|---|---|
| Pages (`XMemPageStore`) | sections of 1024 pages (or a multiple) made with `CreateFileMapping2(SEC_COMMIT)` as needed. One page takes a freed page first; several take fresh consecutive pages of one section (`XMemPageGroup`), and which page backs which frame is decided at its first mapping, by its offset from the group's first mapping. So the GPU pool the game maps later piece first (0x141E86400) lies in address order in one section, under one buffer. Freed pages are zeroed through the store's whole-section view |
| Reservations (`XMemReservation`) | MEM_64K_PAGES without MEM_COMMIT is a `VirtualAlloc2` placeholder (or the game's own piece with MEM_REPLACE_PLACEHOLDER). Mapping splits the 64 KiB slot off and replaces it with a view; a remap unmaps first; unmapping a whole reservation merges it back (`MEM_COALESCE_PLACEHOLDERS`) |
| GPU aliases | a GPU-only reservation (PAGE_NOACCESS plus PAGE_GRAPHICS_* bits) the size of the mappable reservation made just before it is that range's GPU alias: pages are mapped only into the CPU range. `TryLocate` and `CpuAddress` resolve alias addresses |
| Other types | MEM_RESERVE_PLACEHOLDER makes a placeholder for the game to split; everything else goes to `VirtualAlloc(2)` with the low protection byte |
| 4 GiB lines | a reservation whose address the game leaves to the system starts on a 4 GiB line (`AlignedReservations`), as on the console: the game rebuilds addresses there as the base's high dword plus a 32-bit offset |
| XMemAlloc alignment | the alignment code of XALLOC_ATTRIBUTES (bits 24..28, 1 << (code - 1), up to 1 GiB) is honoured; past 64 KiB a block is a `VirtualAlloc2` range of its own |
| Protection | a view is read-only when the reservation's CPU protection is PAGE_READONLY, else read-write (GPU-only ranges included); cache attributes cannot differ between views and are dropped |
| Threads | allocating and freeing lock; mapping does not lock or allocate; reservation lookup reads a sorted array replaced on each new reservation |

The game frees reservations with its own `VirtualFree` import, which the loader does not see; a new reservation drops
every table entry it overlaps.

## The streaming pool

| Allocation | Pages | Then |
|---|---|---|
| GPU pool (0x141E86400) | 11,360 and 2,960, flags 0x280 | mapped into the five placeholder pieces |
| Streaming pool | 99,776 (6.1 GiB), flags 0x380 | mapped in address order into a reservation of exactly that size (flags 0x23), then page by page into a second 3.5 GiB reservation where resources live (about 57,000 calls in ten seconds) |

In the second reservation a resource's pages are whichever pool pages the game picked; the console GPU translates
every 64 KiB page. A slot-133 buffer there whose pages are not consecutive in one section is several desktop buffers
([binding](d3d12x-binding.md#game-memory-on-the-gpu)); the desktop refuses tile mappings onto these heaps.

**DirectStorage page lists.** A request with option bit 0x200000 (0x144ffd6bc) has as destination a pointer into
the game's page table, one frame a page (0x144ffd8c0), and the byte offset into the first page at request +0x10.
`PhysicalPageSink` copies into those frames (`XMemPhysicalMemory.WriteFrames`).

**CopyPageMappingsBatchX (queue slot 31).** (count, batches, pool, pool pages, flags), call at 0x140f2cc7f; method
and layouts named by VIctory. A batch is (destination, range count, ranges), a range (kind, start page, count):

| Kind | Mapping |
|---|---|
| 0 | pool pages from start, in order |
| 1 | pool page start at every page |
| 2 | unmapped |
| 3 | unchanged |

On the console the remap is queue work. `QueuePageMappings` waits until the queue finished everything submitted so
far (its shim fence), then remaps on the CPU (`XMemPhysicalMemory.CopyPageMappings`) before returning.

**The address map follows the page tables.** Every map, remap and unmap points the page, where the GPU addresses it
(its alias, else its CPU address), at views over the section that holds its frame now, or at the null views
([shader translation](shader-translation.md#resources)), so programs read and write the frame the CPU sees.

| Case | Behaviour |
|---|---|
| Buffers placed when a slot-133 resource was made | keep that moment's pages, as do views, copies and indirect arguments on them; once the old frame is mapped elsewhere, writes through them land there. Reported as `[gpu pages]` (`StaleGpuPages`, always on; the first 16 in full, then totals at powers of two). They cannot fault: the section heap stays open |
| A slot-133 buffer over pages another covers (33 times a boot) | replaces the range: the old one leaves the map first (`GameMemoryViews.Remove`), its buffer retires (`RetiredAddressBuffers`) and is released after 8 presents once every queue is past it |

## GPU visibility

On the console a mapped page has one address for GPU and CPU. On PC the GPU gets the same memory, not the same
address:

| Part | Rule |
|---|---|
| Section heaps (`SectionHeaps`) | the store's view of each section opened with `ID3D12Device3::OpenExistingHeapFromAddress`; a view over 1 GiB is refused, so such a section takes a heap per 1 GiB window, each through its own view. A buffer or view stays in one window |
| Budget | these heaps live in the GPU's system-memory segment (DXGI non-local), about half the machine's RAM: about 8 GB on a 16 GB machine, which the 2.2 GiB heap and the 6.1 GiB pool exceed (issue #13). A window opens only while it fits the budget less the process's use and 768 MiB headroom (and `--section-heap-budget`); the address map leaves 1 GiB to slot-133 buffers |
| Lazy windows | a section that does not fit whole is backed in 64 MiB windows opened by the first map or buffer request; pages without a heap read zeros until it opens. Heaps are never released |
| Translation | `XMemPhysicalMemory.TryLocate` gives (section, offset), then a buffer placed over that heap (`CreatePlacedResource`); contiguity ends at each page unless frames are consecutive in one section |
| Limits | no `UpdateTileMappings` onto cross-adapter heaps; these heaps are read over PCIe and take row-major textures only, so tiled console textures need a copy |

**`--evict-windows`** (prototype, programs made on demand). The pool's windows become a cache: a waiting page's map
entry holds the null views and `0x80000000 | window id`, and `gpu_page` (FIVESTAR_WINDOW_FEEDBACK) sets that
window's flag. At the first submission of each present `WindowResidency` opens up to 8 asked-for windows that fit and
releases the least recently asked (not within 30 presents, never one a slot-133 buffer pins); views and heap go 8
presents later. A window opens one frame after its first read. The game's own allocations open by 64 MiB window
(`OpenExistingHeapFromAddress1`, ID3D12Device13) and are never released.

### What the GPU pays for system memory

One dispatch of 67 million 4-byte accesses to a 256 MiB buffer, RTX 4090 (driver 32.0.16.2124), GPU ms by
timestamp, nothing else running (a scratch program):

| Buffer in | load, in order | load, random | load, random in 1 MiB | store, random | atomic add, random |
|---|---|---|---|---|---|
| imported VirtualAlloc memory or section view (the heaps above) | 22 | 224 | 131 | 242 to 274 | 283 to 321 |
| driver heap in system memory (CUSTOM, L0) | 17 | 222 | 1.1 | 241 | 274 |
| video memory, DEFAULT or GPU_UPLOAD (through the BAR) | 0.3 | 8 | 0.8 | 9 | 18 |

Video memory is 25 to 280 times faster at first reads, stores and atomics. The GPU caches memory the driver owns once
read, imported memory not, so the loader's own tables (driver heaps) gain little from video memory. What is left is
the game's memory read for the first time each frame: geometry and streamed data in the pool, constants in the GPU
pool. Measured results: [Measured](#measured).

### The ceiling: twins that are never synced

`--vram-twin-ceiling <presents>[,pool][,<MiB>]` (a measurement, not for play) gives buffers over game memory a twin
in video memory that programs read, copied when made and every so many presents, never synced otherwise; stores
still go to game memory. Twins stop at 5120 MiB (or the MiB given) and where less than 1 GiB of local budget would
stay free. `,pool` twins only the streaming pool's windows; without it the GPU pool's window and every buffer of 1 MiB
or more get one too.

### Video memory images of game memory

A video-memory copy pays only once the GPU's writes can be found: the game calls nearly all of its memory
GPU-writable (of the GPU pool only the first 38 MiB are read-only).

| Project | How it finds GPU writes |
|---|---|
| VIctory (PR #3102; facts from its code and docs) | translated programs set a bit per 64 KiB page at every store; only marked pages come back after a submission |
| XCL's coherent-window shadow | it does not: GPU writes are read back only at Map and after the lists' memory writes |
| This loader | not yet: write marks are a translator change. Without it, the write-combined pieces of the GPU pool can live in video memory at the game's address ([Homes by attribute](#homes-by-attribute)) |

Write watch does not apply to the pools (views of sections); page guards do. The game calls the device right after
mapping (+0x250 with address and page count at 0x141E6C2BB, +0x428 after the five pieces at 0x141E8684C): the hooks
for registering memory with the GPU.

## Memory census

`--memory-census <file>` (`MemoryCensus`) counts, per 64 KiB block, what can be seen of who uses it; `fivestar memory
census <file>` prints bytes per use (CPU to GPU, GPU only, read by the CPU, reads unknown; rule in `CensusUses`), the
allocations and the leading blocks. What each source can see (RTX 4090, a scratch program):

| Memory | VirtualProtect | Write watch | So the census sees |
|---|---|---|---|
| The game's own commits, imported in place | refused (error 87) once imported | exact, with MEM_WRITE_WATCH | CPU writes; not reads |
| XMem pages at the game's address (a second view of a section whose store view is imported) | works, the GPU unaffected | none (a view) | CPU reads and writes, sampled by guards |

- GPU accesses count where the shim records them; addresses programs compute are not seen. An alias page counts at
  its CPU page.
- A page is guarded by its address once in every `--memory-census-guards <n>` scans (2 s each): n = 16 guards every
  mapped page once in 32 s.
- XMemAlloc blocks of 1 MiB or more are census ranges (`xmemalloc`), classed by memory type (`XMemMemoryTypes`).
- The report also gives bytes by declared class against uses, with what the GPU wrote; the home each block would get
  (`CensusHomes`); and the blocks whose reads are unknown, by cause.

### What the census found

Load and about 60 s of the world on an RTX 4090 (`fivestar memory census`, blocks with a count):

| Use | MiB | Mostly |
|---|---|---|
| CPU to GPU | 2,212 | the 2.2 GiB graphics heap (0x2404): written by the CPU every scan, read and written by the GPU |
| GPU only | 3,375 | the 1.6 GiB write-combined XMem range (0x2404 pages) and guarded streaming blocks the CPU never touched |
| CPU reads | 92 | the streaming range and the 100 MiB GPU pool piece |
| Reads unknown | 7,751 | streaming blocks never guarded; the 1.17 GiB coherent heap (0x22004), written by the CPU every scan |
| Idle | 10,046 | the pool's first mapping, the GPU-only alias, idle commits |

Of 32,465 guarded blocks holding textures, the CPU wrote 133; 4,265 changed with no reported write, all but one
written by DirectStorage.

### Classes and homes

Load and 70 s at the first prompt, guards on one page in 16, convert-once off (it shares the guards), MiB of blocks
with a count. XMemAlloc is asked for memory types 0 and 7 only (22 calls, 95 MiB), so every graphics class is
declared through XMemVirtualAlloc's protection:

| Class the game declared | Protect | MiB | Idle | CPU to GPU | GPU only | CPU reads | Reads unknown | GPU-written | Under textures |
|---|---|---|---|---|---|---|---|---|---|
| streaming pages at their second mapping, cached | 0x4 | 10,049 | 204 | 37 | 2,428 | 703 | 6,678 | 12 | 8,477 |
| the pool's first mapping, cached, GPU read-write | 0x2004 | 6,336 | 6,236 | 10 | 72 | 18 | 0 | 100 | 0 |
| commits, cached coherent, GPU read-write | 0x22004 | 2,331 | 805 | 0 | 0 | 0 | 1,526 | 9 | 4 |
| the graphics heap: commit, write-combined, GPU read-write | 0x2404 | 2,199 | 0 | 2,199 | 0 | 0 | 0 | 272 | 563 |
| pages, write-combined, GPU read-write | 0x2404 | 1,664 | 64 | 2 | 1,598 | 0 | 0 | 455 | 1,145 |
| pages, write-combined, GPU read-only | 0x8404 | 27 | 0 | 12 | 0 | 15 | 0 | 27 | 0 |
| other commits and pages, cached | 0x2004, 0x4, 0x1004 | 80 | 30 | 0 | 0 | 4 | 46 | 0 | 37 |

| Home (`CensusHomes`) | MiB | GPU-written | CPU read seen | Reads unknown |
|---|---|---|---|---|
| Video memory behind the BAR (declared write-combined) | 3,826 | 754 | 16 | 0 |
| Video memory alone (only the GPU touched it while guarded) | 797 | 78 | 0 | 0 |
| System memory in place | 2,448 | 36 | 282 | 2,145 |
| Texture bytes (a desktop texture holds the copy the GPU reads) | 8,518 | 6 | 442 | 6,347 |

| Unknown reads (8,492 MiB) | MiB | Why |
|---|---|---|
| Streaming pages no guard reached | 6,678 | 6,306 under textures, 2,868 written only by DirectStorage; remapped faster than a guard comes round (614,114 remaps over 160,786 blocks); their home does not depend on it, since texture bytes are copied |
| Coherent heaps | 1,526 | no guard once imported; declared CPU-cached |
| Outside every followed range; small commits | 243; 46 | |

Where guards reached, the CPU reads streaming pages (703 MiB) and even the write-combined GPU read-only piece (15 of
27 MiB), so neither can live in video memory alone. 754 of the 3,826 MiB bound for the BAR are GPU-written (copies,
bottom-of-pipe writes, UAVs).

## Homes by attribute

Every block has one home, its only copy, so a wrong home costs speed, never correctness. Homes are chosen when the
game reserves or commits memory, from the attributes it asks for:

| The game asks for | Home | Why |
|---|---|---|
| CPU write-combined, GPU access (0x2404, 0x1404, 0x8404) | video memory the CPU writes through the BAR, mapped at the game's address (`--bar-graphics-memory`) | the CPU writes it combined and does not read it back (a CPU read of write-combined memory is slow on any machine); the GPU reads it 25 to 280 times faster there |
| CPU cached (0x4, 0x2004, 0x22004, 0x1004) | system memory, in place (today's path) | the CPU reads it at full speed; the census saw the CPU read the 0x1004 piece |

**BAR home (`BarHeapMemory`).** A GPU upload heap's CPU mapping is made at CreateHeap; holding the rest of the
address space around that call puts it at the game's address, for 32 MiB to 3 GiB (smaller heaps come from an
existing driver mapping). CPU writes reach the GPU at the next ExecuteCommandLists, GPU writes are seen after the
fence. Windows refuses VirtualProtect, decommit and release on the mapping, so the game's own VirtualFree cannot pull
it from under the GPU. Adjacent 64 MiB pieces of one range can have different homes. Without GPU upload heaps (D3D12
options 16: no resizable BAR, or an older driver or Windows), without the heap's size plus 1 GiB left in the local
budget, or when the heap cannot be made or placed at the game's address, the memory stays system memory with one
warning naming why, and the boot goes on. On an adapter with unified memory (the D3D12 architecture query:
UMA or cache-coherent UMA; integrated GPUs, handhelds) no video-memory home applies, as system memory is the GPU's own
there: the memory stays in place and the log names the rule (`memory homes: ...`, `AdapterMemory`).

**Why the device was lost.** The heap was made with flag 0x800, meant as ALLOW_WRITE_WATCH (0x200) but
D3D12_HEAP_FLAG_CREATE_NOT_RESIDENT: the GPU's first write into the never-resident heap hung it (Aftermath: a
front-end write that failed to translate its address). WARP ignores residency, so the tests there passed. The driver
takes every kind of GPU write into a resident upload heap (copies on all three queues, unordered access,
WriteBufferImmediate, query resolves). `FIVESTAR_BAR_PROBE=1` (with the option) runs copies of the loader's own into
the heap's last page once a second and each of the game's first copies into it first (`BarHeapProbe`); the
removal report counts the GPU writes recorded into the heap by kind.

**State: on by default** (`--no-bar-graphics-memory` turns it off). With the flag fixed the heap holds the whole 2.2 GiB
through the boot, and a frame at the first prompt takes a third less ([Measured](#measured)): the hair simulation's
passes take a third of their time and ped skinning a fifth less; the matrix multiply costs the same, as its data is
not in this heap.

**The write-combined page ranges (tried, parked).** The census's 1,664 MiB of 0x2404 pages are two ranges
(census of a 250 s boot, 64 KiB blocks):

| Range | Blocks | Each block mapped | CPU writes, reads | GPU reads, writes (recorded) | DirectStorage | Under textures |
|---|---|---|---|---|---|---|
| the 1,617 MiB reservation (flags 0x23) | 25,874 | once, never remapped | 0, 0 | 6,519, 6,926 | 0 | 18,324 blocks |
| the 47 MiB piece of the GPU pool's placeholder | 752 | once | 720, 13 | 3,053,589, 22,767 | 0 | 0 |

A frame mapped once and never again is what a BAR heap can hold: its bytes live at one address. It would take:

| Step | What |
|---|---|
| Reservation | the reservation (or the placeholder piece, freed first) becomes a GPU upload heap steered to its address, as for the graphics heap |
| First mapping | binds the frame to its place in the heap: the page store records (heap, offset) for the frame instead of its section page and copies the section page's bytes in; the frame's first mapping (the idle pool mapping, flags 0x2004) must then never be read or written, which the census shows but nothing enforces |
| Everything that finds a frame | `TryLocate`, the address map, placed buffers, `WriteFrames` and the zeroing on free go to the heap for a bound frame |
| Remap, unmap, free | copy the bytes back to the section page and unbind, or refuse the heap for that reservation from then on; none seen in a boot |
| Budget | 1.6 GiB more local memory on top of 2.2 GiB: needs a local-budget check and the system-memory path as the fallback |

The piece is where the gain looked to be: it is read by the GPU on almost every recorded access, and it is small. The
big range is GPU-only and mostly under textures, whose desktop copies already live in video memory, so it would gain
little. Not yet confirmed: which pool's frames the big range takes (the 0x380 streaming pool's, by its size).

A trial built the steps above for the GPU pool's write-combined pieces (the 47 MiB 0x2404 one and, sharing its heap,
the 27 MiB 0x8404 one) and lost: the loader's descriptor mirroring reads the table records in those pieces on the CPU,
and through the BAR that runs at about 50 MB/s ([Measured](#measured)). The pieces can go to video memory once the
mirror stops reading them there (a system-memory copy of the records, or no CPU read). A later census named the
readers: the mirror reads the 0x8404 piece (1,549 loader accesses through the game's views, none to the others), and
the game's only CPU access to the 0x2004 piece is a cache-line write-back loop (CLWB, 0x144e4b680 in 0x144e4b670), no
read of GPU results. So `--bar-pool-pieces` takes the 0x2004 and 0x2404 pieces (GPU read-write, at least 32 MiB) and
leaves 0x8404 out.

**Where the GPU's accesses land.** Accesses the shim records (a view, copy or argument naming a range, not bytes),
by allocation, same census:

| Allocation | MiB | Home today | GPU reads | GPU writes | CPU writes | CPU reads |
|---|---|---|---|---|---|---|
| GPU pool piece 0x2004 (cached, GPU read-write) | 100 | section import | 15,974,372 | 16,513 | 12,975 | 23,077 |
| GPU pool piece 0x8404 (write-combined, GPU read-only) | 27 | section import | 4,820,211 | 432 | 23,921 | 1,325 |
| GPU pool piece 0x2404 (write-combined, GPU read-write) | 47 | section import | 3,053,589 | 22,767 | 720 | 13 |
| streaming pages (0x4 reservation) | 24,576 reserved | section import | 2,666,170 | 518 | 17,071 | 139,513 |
| graphics heap 0x2404 | 2,199 | commit import (`--bar-graphics-memory`: BAR) | 1,955,249 | 33,947 | 62,963 | 0 |
| coherent heap 0x22004 | 1,172 | commit import | 140,657 | 29,439 | 477,021 | 0 |
| 1.6 GiB range 0x2404 | 1,617 | section import | 6,519 | 6,926 | 0 | 0 |

Where each block belongs, by who touches it:

| Use | Home |
|---|---|
| GPU writes, CPU never reads (the 1.6 GiB range; GPU outputs) | plain video memory (a default heap): the GPU is fastest there, writes included |
| CPU writes, GPU reads, no CPU reads back (the graphics heap, the 0x2004 and 0x2404 pieces) | video memory behind the BAR, at the game's address |
| The CPU reads it, the loader included (streaming pages; the table records the descriptor mirror reads in the 0x8404 piece) | shared system memory: a CPU read through the BAR runs at about 50 MB/s |

Where two hot programs' buffers live (`--trace-views`, one dispatch each): CS_PedStandardSkinning_5 reads its large
streams (895,654, 2,400 and 1,050 records) from the 0x2004 piece and its bone matrices and a 4.9-million-record buffer
from the graphics heap; CS_MatMulAlignedOperation reads a 99,000-record buffer in the streaming pool (through its GPU
alias) and a 3.1-million-record buffer in the 1.6 GiB range.

**The 1.6 GiB range in plain video memory (`--plain-video-pages`, `XMemPlainPages`, `PlainHeapMemory`).** The CPU
never touches the range (census: no CPU access, no DirectStorage write), so it needs no CPU mapping and no BAR: a
default heap of the reservation's size is the GPU's home of every frame mapped into it.

| Part | How |
|---|---|
| The reservation | stays the game's placeholder with views of the frames' sections: the game computes addresses in it, and the CPU's views stay as they were |
| Mapping a frame | binds the frame to the heap page at its offset; its bytes come in by a GPU copy (none for a zero frame into a page never used) |
| A second mapping | the game maps the range's frames at other addresses too (over the skinning outputs: 29 smaller buffers, 43.5 MiB): the GPU reaches the frame in its heap page there as well (`TryLocate`, the address map, placed buffers), so nothing is copied and nothing diverges |
| Unmap, remap | the frame's bytes go back to its section by a GPU copy once the game's queues have finished; free only unbinds |
| A page-list write (DirectStorage) | copied into the heap after it |
| CPU reads | ours through the store's view are counted; the game's views of a bound frame are guarded (PAGE_GUARD): the first touch of each 4 KiB page is counted and warned with its instruction, and the touch reads or writes the section, not what the GPU wrote |
| Budget | the range's size plus 1 GiB left in the local budget; without it, or on a unified-memory adapter, the range stays system memory with one log line. `--local-memory-cap <MiB>` reads the budget as a smaller card's |

`--plain-video-pages-part 49b0000:4b00000` puts only the two skinning output buffers (75 MiB) there. With the graphics
heap in video memory in both, at the first prompt: 187.4 against 141.1 ms a frame, ped skinning 51.9 against 2.1 ms of
pass time, hair simulation 29.7 against 3.7 ms, the same 15 skinning passes a frame. The skinning programs' stores into
host memory (about 10.8 MB a frame) were most of their time; the census's count of recorded GPU reads (6,519) missed
them, as the programs reach the buffers through descriptor tables.

**State: on by default** (`--no-plain-video-pages` turns it off), and with it `--bar-pool-pieces` (`--no-bar-pool-pieces`).
At the first prompt, one build, the graphics heap in video memory in all ([Measured](#measured)): the whole range in
plain video memory 134.2 ms a frame, with the pool's 0x2004 and 0x2404 pieces behind the BAR as well 127.3 ms, the
pieces alone (the range left in system memory by the budget) 176.8 ms. The matrix multiply reads both: 13.1 ms of pass
time a frame with neither, 10.8 with the range, 6.5 with the pieces, 3.7 with both. The range costs 1,617 MiB of local
memory and the pieces 147 MiB, on top of the graphics heap's 2,199 MiB. In a boot 5,084 of the range's frames were bound
and mapped 20,790 times elsewhere, none copied in or back, and no CPU touch of a guarded view was seen.

`--memory-census` also writes `<census>.passes.txt` (`CensusPasses`): the accesses a list names with its pipeline
bound (root addresses, vertex and index buffers, indirect arguments) by pipeline and allocation, and with
`--memory-census-guards` the game's guarded CPU reads by instruction address. Views written into descriptor heaps
are not tied to a draw, so programs bound only through descriptor tables (skinning, the matrix multiply) do not show.

## Measured

RTX 4090 unless named; queue #1 GPU ms a frame where a scene is named.

| What | Result |
|---|---|
| `--gpu-upload-heaps` (loader tables in video memory) | 204 against 212 ms of GPU work a frame in one cutscene; samples vary by 3% |
| CPU access to a GPU_UPLOAD mapping (benchmark) | writes 21 GB/s, reads 14 MB/s |
| CPU access to the steered BAR heap | memcpy writes 5.9 GB/s; reads 50 MB/s, 1.2 GB/s with streaming loads (the texture fills' path) |
| Steering a 2.2 GiB upload heap | 150 ms; on the game's device 11 ms |
| Pool twins, 5 of 6.1 GiB (`--vram-twin-ceiling ...,pool`) | spotlight cutscene 149.7 without, 161.6 with; yard 303.9 without, 291.8 with: within the spread between boots (165.1 a build earlier) |
| Full twins (5.6 GiB: GPU pool window and buffers of 1 MiB or more) | device lost 30 s after the first world frame: programs read GPU-written counts up to 60 presents old |
| Leading programs replayed alone (`fivestar shader replay --game-memory video\|system`, median of 10) | CS_HairTileClassify 33 to 38 ms in the frame, 0.011 ms replayed in either memory; CS_PedStandardSkinning_8 15 to 17 ms (268 dispatches), 0.005; CS_MatMulAlignedOperation 12 to 20 ms, 0.004 to 0.005; CS_ScreenProbes_GenerateShaderBins 7.5 to 9 ms, 0.011 to 0.012; CS_ProjDecalClassify 5 to 17 ms, 0.010 to 0.012 |
| `--indirect-batch` over a boot | 5 million clamps to 340 thousand passes; 303.9 to 241.7 and 149.7 to 119.9 ms, every program's pass time unchanged |
| `--bar-graphics-memory`, before the heap flag fix | device lost about 25 s into boot (the heap was made not resident) |
| `--bar-graphics-memory` against without, two boots each, prologue to the "Move around" screen | queue #1 busy 95 and 96 against 164 and 165 ms a frame at 90 s, 107 and 110 against 181 and 183 at 120 s, 174 and 175 against 272 and 276 at 150 s; the screen reached at 164 and 166 s against 180 s; frames there 302 and 316 against 379 ms; the stability gate's rows pass in all four; I10 (one boot each with a capture run) passes without, fails with: one frame of 34 with a white streak (worst block 113 against 75), main's intermittent band |
| `--bar-graphics-memory` against without on a later main, one boot each | queue #1 busy 51 and 57 against 119 and 132 ms a frame at 90 and 120 s; 222 and 237 frames in 30 s against 140; per run (all queues): smh_sim CS_SolvePerVertConstraint 2.0 against 6.6 ms, smh_gen CS_InterpolateStrands 3.9 against 11.5, the pipelines past the top fifteen 0.032 against 0.081; CS_PedStandardSkinning_5 1.36 against 1.38, CS_MatMulAlignedOperation 1.25 against 1.21 (the boot with it ended at 135 s in a constant copy of an unmapped page, since fixed) |
| On by default against `--no-bar-graphics-memory`, one build on the main with the glass fix, two boots against one, complete GPU timings | the "Move around" prompt at 167 and 171 s against 190 s; frames there 181.7 and 180.5 against 273.3 ms (108, 108 and 71 frames of the frame log before the capture run; ten timeline frames: 181.1 and 180.6 against 272.4); queue #1's pass time 175 and 175 against 261 ms a frame; by family, pass time a frame: hair simulation 27 and 26 against 75 ms, ped skinning 46 and 46 against 59, the matrix multiply 11 and 11 against 13; the gate passes at the prompt in all three (a run of 200 presents): one-frame check 0 frames over (worst block 4.7, 4.6 and 7.5; 74 allowed), frame to frame worst block 74, 72 and 180; no pale blocks on the interior glass in the cutscene runs |
| The GPU pool's write-combined pieces in video memory too (trial, two boots) | a loss: 30 to 65 frames in 30 s against 140 without; the loader's submit path takes 0.8 to 1.1 s a frame, of it descriptor mirroring 0.6 to 0.8 s, reading table records in the pieces through the BAR |
| The two skinning output buffers (75 MiB of the 1.6 GiB range) in plain video memory against not, graphics heap in video memory in both, one boot each, frames at the first prompt | 141.1 against 187.4 ms a frame; queue #1 136.4 against 183.2; ped skinning 2.1 against 51.9 ms of pass time, hair simulation 3.7 against 29.7, the same 15 skinning passes a frame; none of the range's frames copied back |
| The whole range in plain video memory; with `--bar-pool-pieces` too; the pieces alone (`--local-memory-cap 4096`: the range does not fit and stays system memory, logged); one boot each on one build | 134.2, 127.3 and 176.8 ms a frame; queue #1 136.0, 116.6 and 169.2; the matrix multiply 10.8, 3.7 and 6.5 ms of pass time |
| Shader stores and loads by the heap a 256 MiB buffer lives in (`HeapRateProbeTests`, one dispatch of 64 Mi threads) | scattered stores 9.1, scattered loads 7.7, stores in order 0.4 ms in a default heap, the same in a GPU upload heap and in reserved buffers with tiles on either; 296.5, 244.2 and 10.7 ms in write-combined system memory |

The twin and replay rows said a frame is bound by how its work is serialized, not by where game memory lives; the
heap in video memory says otherwise for the passes reading the graphics heap: system memory read over PCIe costs them
two to three times their time.

## Unknown

- The meaning of `xmemFlags` and of the page-allocation flags (0x180, 0x280, 0x380); whether pages must be physically
  contiguous; mapping into 2 MiB (MEM_LARGE_PAGES) reservations, which take one frame per 32-page cluster and are
  not supported here.
- The working-set structure beyond its first two qwords, and the 0x20000000 flag bit.
- Alignments the console may give that the loader does not: frame runs aligned to a large page for those page flags,
  and 4 MiB alignment for an XMemAlloc block with XALLOC_PAGESIZE_4MB. Neither has shown up in a fault.

## Options

| Option | Meaning |
|---|---|
| `--section-heap-budget <GB>` | at most this much of the page sections backed on the GPU (default: what the budget leaves); the rest opens as used or reads zeros ([GPU visibility](#gpu-visibility)) |
| `--in-place-window <MB>` | the largest heap opened in place over game memory (64 to 1024 MB, a power of two, default 1024): sections and, with ID3D12Device13, the game's own allocations open in windows of it as used. XCL users on NVIDIA lost the device at the world load less often with 512 |
| `--evict-windows` | prototype, off: section windows as a cache over the budget ([GPU visibility](#gpu-visibility)) |
| `--reserve-gpu-system-memory <GB>` | debugging: upload buffers of this size held from device creation, so the budget is as tight as on a machine with less RAM; they take that much RAM |
| `--bar-graphics-memory`, `--no-bar-graphics-memory`, `--bar-graphics-memory-mib <n>` | on (the second turns it off): the game's committed write-combined graphics memory (at least 32 MiB, address left to the system) is a GPU upload heap at the game's address; the third puts only the first n MiB of each such allocation there (a bisect by range). `FIVESTAR_BAR_PROBE=1` adds the probe ([Homes by attribute](#homes-by-attribute)) |
| `--bar-pool-pieces`, `--no-bar-pool-pieces` | on (the second turns it off): the GPU pool's placeholder pieces the GPU writes and the CPU writes without reading back (the 100 MiB 0x2004 one, whose only CPU access is a cache-line write-back, and the 47 MiB 0x2404 one) are GPU upload heaps at their address; pages are copied in when mapped and back to their section when unmapped or remapped; the 0x8404 piece, whose table records the descriptor mirror reads, stays system memory ([Homes by attribute](#homes-by-attribute)) |
| `--plain-video-pages`, `--no-plain-video-pages`, `--plain-video-pages-part <offset>:<bytes>` | on (the second turns it off): the write-combined, GPU-writable range the game reserves anew (1.6 GiB) has its GPU home in a default heap, the CPU's views guarded; the third puts only that part of the range there (hex; `49b0000:4b00000` is the two skinning output buffers) ([Homes by attribute](#homes-by-attribute)) |
| `--local-memory-cap <MiB>` | debugging: the GPU's local budget reads as at most this much, so the video-memory homes are chosen as on a card with less video memory, their fallbacks included |
| `--gpu-upload-heaps` | an A/B, off: the descriptor window, address map and user-data ring in GPU upload heaps where the device has them (D3D12 options 16; `GpuUploadHeaps`, after Kelvaroq's patches 0022 and 0039) |
| `--vram-twin-ceiling <presents>[,pool][,<MiB>]` | a measurement, not for play: twins in video memory ([the ceiling](#the-ceiling-twins-that-are-never-synced), `VramTwins`) |
| `--memory-census <file>`, `--memory-census-guards <n>` | the census ([Memory census](#memory-census)) |
