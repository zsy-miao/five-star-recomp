# D3D12.X binding

How the game's descriptors, root arguments and GPU addresses reach the translated programs. Every list runs one
`BindlessRootSignature`; the game's root arguments become the programs' user SGPRs, descriptor records live in a
window the programs read, and every other address goes through an address map of game memory. Code:
`src/FiveStar.Loader/Shims/D3D12X/Binding`. Overview: [D3D12.X shim](d3d12x-shim.md); the program side:
[shader translation](shader-translation.md#resources).

```mermaid
flowchart LR
  rs["device 16<br/>game root signature"] --> layout["RootLayout<br/>SGPR offset per parameter"]
  args["list 35 to 46<br/>tables, constants, root views"] --> ud["list user SGPRs<br/>wrapper +0x800"]
  layout --> ud
  table["table GPU handle"] --> win["descriptor window<br/>record offset"] --> ud
  draw["draw / dispatch<br/>list 12 to 14, 61"] --> ring["UserDataRing block"]
  ud --> ring --> cbv["root parameter 0<br/>cbuffer UserData"]
  addr["console GPU address"] --> map["address map<br/>per 64 KiB page"] --> views["raw SRV/UAV pairs<br/>over game memory"]
```

| Program reads | Through | Section |
|---|---|---|
| A table's k-th descriptor | the descriptor window, record at table pointer + k × 32 | [descriptor window](#descriptor-window) |
| A buffer V# | the record's dwords 0 to 3, a hardware V# | [buffer records](#buffer-records) |
| A root constant, table pointer, root view address | user SGPRs, uploaded per draw | [root signatures and user data](#root-signatures-and-user-data) |
| Any 64-bit address | the address map | [address map](#address-map) |

## Game memory on the GPU

The address table (`XboxPlacedResources.Addresses`) maps console GPU ranges (on the console GPU address == CPU
address) to desktop buffers. The address map and every record are built from it.

| Range | Desktop buffer |
|---|---|
| Slot-133 resource over XMem pages | the store's whole-section view opened with `ID3D12Device3::OpenExistingHeapFromAddress`; one placed buffer per run of pages contiguous in one section (ALLOW_CROSS_ADAPTER, flags reduced to UNORDERED_ACCESS). The game's object is the first run's buffer; GetGPUVirtualAddress returns the console address |
| Memory the game committed itself (the 2.2 GiB PAGE_GRAPHICS heap) | the whole allocation opened as a heap at its first miss, one placed buffer (`XboxGameMemoryBuffers`); 3,259 slot-133 buffers of a boot share it, their offsets moved by `BufferViewRanges` and `BufferCopies` |
| Anything else | a committed buffer, not shared |
| A slot-133 texture | a desktop texture of its own, filled from the game's bytes unless the GPU writes it ([GPU resources](gpu-resources.md)) |

- `OpenExistingHeapFromFileMapping` rejects the pagefile sections; `UpdateTileMappings` does not take cross-adapter
  heaps, so one resource cannot span sections. The page store therefore gives a multi-page allocation consecutive
  pages of one section ([physical memory](physical-memory.md)); the 0xAE00000-byte pool is one buffer.
- A buffer split over two sections is two desktop buffers: a slot 18/19 view goes to the run holding its first
  element and is cut at the run's end (16 of 3,388 buffers in a boot); elements past the cut read 0.
- The console GPU writes only graphics memory (PAGE_GRAPHICS_READWRITE / _EXECUTE_READWRITE, MEM_GRAPHICS;
  `GraphicsAllocations`). Other allocations get a buffer without unordered access: the map names a null UAV and
  writes are dropped, warned once per allocation.
- CBVs (slot 17) translate their address the same way and grow to 256 bytes; an address outside known memory or off
  256-byte alignment (the console takes 16) gets a null CBV, logged once.

## Heaps and records

The game's shader-visible view and sampler heaps take title memory from its hook (allocator id 128, object type 4),
and heap slots 9 and 10 both return it: a CPU or GPU handle is the address of the descriptor's 32-byte record, as on
the console. Dword 0 of a record is the desktop index behind it; slots 17 to 22, 61 and 70 write it with the view, so
the game's own record copies (its per-draw tables) carry desktop indices.

Desktop view heap layout (`DescriptorWindow`):

| Index | Holds |
|---|---|
| 0, 1 | raw SRV and UAV over the descriptor window (`GPU_MEM_HEAP`) |
| 2 to 5 | null descriptors of the mesh fallback table (root parameter 1); 5 is what a record naming nothing reads |
| 6 | sink for views no descriptor is left for |
| 7 | the address map (`GPU_MAP_HEAP`) |
| 8, 9 | the null SRV and UAV unmapped pages name |
| 10 to 20 | null textures per dimension (`NullTextureSlots`) |
| 21 on | game descriptors (`FIVESTAR_FIRST_GAME_VIEW`), in 4096-descriptor pages up to 1,000,000 (tier 2) |

| Part | Rule |
|---|---|
| Remap (`DescriptorRemap`) | the game's 1,245,184 descriptors fall into 304 pages; a page takes the next of 244 desktop pages at its first write (a lock only then). Views past all 244 go to the sink, warned once |
| CPU-only view heaps | title memory too (eleven of 3,128); every view written there takes the next descriptor of a 65,536-descriptor ring (`DescriptorRing`). A descriptor is never handed out again while its own record still names it or a submission that read it is in flight (ring pinning; the generation is in dword 5). Never mirrored |
| Copies (23, 24) | in runs both sides share: records within title heaps and from CPU-only heaps; a desktop copy plus record writes from a desktop heap; a desktop copy of what each record names out of one |
| CBVs (17) in a title heap | raw SRVs over the same bytes (`AddressBufferViews`): programs read every V# as a ByteAddressBuffer (GPU-based validation #939) |
| Views in desktop (non-title) heaps | fields kept by handle (`DesktopRecords`) and written into records copied into a title heap |
| SetDescriptorHeaps (32) | binds the desktop heaps; a root signature set before any heap binds the main heaps first |
| Samplers | 2048 (the game asks for 128), game index = desktop index; 1024 to 2047 (`STATIC_SAMPLER_BASE`) hold the programs' literal S#s at an FNV-1a slot of their words (`StaticSampler`, `StaticSamplerHeap`, read from `static-samplers.txt` beside the DXIL); 18 such S#s in 6,011 programs |

## Buffer records

A buffer view's record is a hardware V# (`BufferRecord`, `BufferRecords`): programs read V#s from tables and build
pointers from their base (`MS_VS_Transform_PositionOnly` loads through base + 0x40).

| Dword | Holds |
|---|---|
| 0, 1 bits 0-15 | a read-only view's console GPU address, or the desktop heap index with base_hi 0 |
| 1 bits 16-29 | stride: 16 for a CBV (float4 rows), the structure, the format's element, 0 raw |
| 2 | num_records: rows, elements or bytes (program code only) |
| 3 | gfx10 unified format (bits 12-18), DST_SEL (0-11), OOB_SELECT (28-29): CBV 32_32_32_32 FLOAT / 1, structured 32 UINT / 0, typed the view's format / 1 (B8G8R8A8 swizzled), raw 32 UINT / 3 (`BufferFormatCodes`) |
| 4 | the desktop index, when dword 0 holds an address; the window mirror keeps it here for every record |
| 5 | the descriptor's ring generation (ring pinning) |

| View | Gets the address when |
|---|---|
| SRV, CBV, slot 70 | the address map has a view for its pages now (`GameMemoryViews.Maps`) or the address table covers it |
| UAV | the table's range is the view's own desktop resource, so writes land where the command processor reads |

The first 8 records of each reason that keep the heap index are logged. Counts are the game's, before the view is
fitted to the desktop buffer; V#s programs build themselves (`VS_Clear`: 0x11014fac) use the same words. Texture
records keep dwords 1 to 3 at 0.

**Raw views at kept-index slots** (`RawBufferViews`). A program may read a record that keeps its heap index as a
ByteAddressBuffer at that index: such SRVs, UAVs and slot-70 views are written raw over the same bytes (null when off
16-byte alignment or without an element size). Based records are left alone.

## Descriptor window

A buffer in write-combined system memory (custom heap, UAV), heap-relative as on the console: a 32-bit descriptor
address is relative to its heap, and the game builds such addresses itself (PositionOnly reads its V# at root
constant 2 + (root constant 0 & 0x3ff) × 32).

| Offset | Holds |
|---|---|
| 0 | one 32-byte record per game view descriptor, in game order, room for 2,097,152 |
| 0x4000000 | a 1024-record null table (a handle outside both heaps reads it, warned once) |
| 0x4008000 | one 16-byte record per sampler; the sampler heap is its own space based at 0 (Scaleform's FTexTG reads S#s at a root constant + index × 16) |
| past the records | `WindowGuard` table, cap table, span table, store-trace ring (`TRACE_BASE` 0x04018100), window flags, mesh probe ring |

- A table's user SGPR is the window offset of its first record, so `MemLoad(table + k * 32)` reads its k-th record
  wherever the game put the table.
- Records are mirrored when the shim writes them and at SetRootDescriptorTable: the root signature's span, at least
  64 records (`DefaultTableRecords`), skipping unchanged ones (a shadow array). The game places descriptors at its
  own binding offsets, past what root signatures declare (`default_ps_tex` reads record 1 of a one-descriptor table).
- Draws also note their tables' records, and the queue mirrors them again before the recording runs: the game fills
  some tables after recording the work that reads them.

The console reads a table's records when the work runs, not when it is recorded: SetRootDescriptorTable puts only the
table's address into the program's user SGPRs, and the program loads each record from heap memory as it executes; the
API lets descriptors change after recording, until execution. So the mirror at submission is the one that matches the
console: a record the game rewrites between a bind and the submission (about 550 a frame at the prompt) reaches the
draw with its new value there as well. Only a record rewritten while a submission that read it is still on the GPU
would differ.

**Window guard** (`WindowGuard`). A program's store or atomic through a 32-bit pointer would land in the window: the
prelude drops it and counts it per program; each captured present names those programs. The cap table counts
threads and groups past the superstep and round caps per program; the span table drops stores whose high dword is
past the 47-bit user space.

## Root signatures and user data

| Part | Rule |
|---|---|
| Device 16 | the RTS0 part becomes a `RootLayout`: parameters packed into user SGPRs in order (table 1, root constant 1 each, root view 2), from s8 for graphics and s4 for compute ([pipeline cache](pipeline-cache.md#bindings)) |
| List 33, 34 | keep the layout; set the bindless root signature and the fallback table |
| List 35 to 46 | write user SGPRs: a table its window offset, constants their values, a root view the console address as passed (its memory gets a buffer if none covers it). Graphics SGPRs 8 to 15 also go to dwords 0 to 7 for mesh and geometry programs |
| Draws, dispatches (12 to 14, 61) | upload the user data when it changed to a 512-byte block of `UserDataRing` (64 MiB, write-combined, a block reused once its recording's last submission has finished) and point root parameter 0 (a root CBV) at it: the dwords up to the root signature's last SGPR, and at least every SGPR the stage has (graphics s0 to s31, compute s0 to s15; `UserData.Used`) |
| Reset (10, 139) | clears the binding state |

`--user-data-constants` sets parameter 0 as 32 root constants instead; programs must read them so
(`FIVESTAR_USER_CONSTANTS`), so it takes programs made on demand with a program cache and pipeline key of their own.

A program reads SGPRs its root signature has no parameter for. `PS_DeferredPedTexturedNC` takes its texture table
from s15 and its sampler table from s16 (S# at s16 + index × 16, sampler 80 for a ped's decals), while its root
signature has 7 SGPRs, s8 to s14: both read 0, the start of their heap, as nothing writes them. An upload that ended
with the root signature's SGPRs rounded to 16 bytes (16 dwords) left s16 to what the block held from the recording
that had it before: not 0 in one draw in ten, which then read its sampler records from elsewhere and sampled with sampler 0. The character's
shirt at the first prompt (13 draws) showed its front print repeated over the back in about half the frames, in
other draws each frame.

## Address map

Programs read a root view's address, and any pointer or V# the game builds in memory, as a console GPU address
(`VS_Clear` builds its V# from a root SRV, as about 970 of 2,591 sampled programs do). `GameMemoryViews`:

| Rule | Detail |
|---|---|
| Views | every range the address table gains (slot-133 runs, game memory, the upload ring) gets a raw SRV and UAV per 256 MiB (each up to 512 MiB), from 4 reserved remap pages (8,192 pairs); no UAV on the upload buffer |
| Map | write-combined system memory naming, per 64 KiB page, its chunk's pair and offset; 64 spans of 4 GiB (layout in [shader translation](shader-translation.md#resources)) |
| Page tables | every XMem map, remap and unmap repoints the page where the GPU addresses it ([physical memory](physical-memory.md#the-streaming-pool)) |
| Replaced ranges | leave the map (null views) before their buffer is released past the GPU's work |
| Early ranges | those added before the game's view heap exists wait for it |

## Measured

| What | Result |
|---|---|
| User data as root constants (`D3D12XUserDataBenchmarks`) | 30 to 47 ns a draw against about 130 through the ring |
| Mirroring at submission, a boot of 1,638 presents | 3.6 million ranges, 0.5 s to mirror, 0.8 s to note |
| `buffer_load_format` / `idxen` users in 2,591 programs | 1,121 / 1,669: with dword 3 at 0 every typed load read (0, 0, 0, 1) |
| Ring pinning, one boot | 59,565 descriptors passed over in 5.7 million; the ring comes round about every 18 presents in the world |

## Options

| Option | Meaning |
|---|---|
| `--mirror-table-records full\|<n>` | records every table bind mirrors (default 64); `full` (1024) gives the lighting passes their inputs but mesh programs then read data they hang on |
| `--no-mirror-table-reach` | do not mirror as far as the programs' reach |
| `--no-mirror-at-submission` | no second mirror before a recording runs |
| `--mirror-whole-heap` | a test: every submission also mirrors the next part of the whole view heap |
| `--ring-pinning` | accepted and ignored: ring pinning is always on |
| `--user-data-constants` | user data as root constants (above) |
| `--no-window-guard` | no guard on window stores |

## Unknown

- Whether root constants take one SGPR per value (they are always last, so the metadata cannot tell), and what
  graphics s0 to s7 and compute s0 to s3 hold.
- Whether the game reads descriptor fields back from title memory; whether the console's view increment is 32 bytes
  (the table copy at 0x144d9efc0 assumes it); whether descriptors in the pool past the heap's end are bound as tables.
