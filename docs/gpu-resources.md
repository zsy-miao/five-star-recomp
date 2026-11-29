# Resources at console GPU addresses

On the console a texture is memory in the console tiling ([xg.md](xg.md)) at a GPU virtual address. The CPU fills
it (DirectStorage into the scatter-mapped streaming range, game copies), the GPU reads it through descriptors that
carry the address (device slot 70), and render targets and UAVs are written by the GPU. The PC GPU cannot read a
tiled texture from a heap over game memory (such heaps take row-major layouts only, [physical-memory.md](physical-memory.md)),
so the D3D12.X shim keeps a desktop texture per address and copies the memory into it. Buffers stay placed over the
game's pages ([d3d12x-shim.md](d3d12x-shim.md)). Code: `src/FiveStar.Loader/Shims/D3D12X/Resources`.

## Addresses

| Memory | GPU address | Where the CPU reads it |
|---|---|---|
| XMem pages (64 KiB, mapped by the game) | the mapped address | the same address |
| The streaming range | GPU-only alias range | the CPU range at the same offset |
| Memory the game committed (XMemVirtualAlloc with MEM_COMMIT) | the same address | the same address |

Translated programs reach buffer memory at these addresses (root descriptors, V#s and pointers the game builds)
through the address map of the buffers the shim placed there ([d3d12x-shim.md](d3d12x-shim.md#binding)).

The game reserves its 6 GiB streaming range twice: a CPU range (xmemFlags 0x21, PAGE_READWRITE, 0x141E6C1A6) and a
GPU-only range of the same size (0x3, PAGE_NOACCESS | PAGE_GRAPHICS_NOACCESS, 0x141E6C1CB). Pages are mapped only
into the CPU range (scatter mapping at 0x140F2CC3E); the address a texture's view carries is CPU address - CPU base
+ GPU base (0x144ECC8F0, bases at 0x149E1DAC0 and 0x149E1DAD0). The XMem shim pairs a GPU-only reservation with the
mappable CPU reservation of the same size made just before it (`XMemReservation.CpuView`); address lookups
(`XMemPhysicalMemory.TryLocate`, `CpuAddress`) go through the pair, so placed buffers at GPU-range addresses land on
the same pages.

## Textures

```mermaid
flowchart LR
    S133[slot 133 texture] --> R[(registry by address)]
    S70[slot 70 view] -->|address in registry| R
    S70 -->|readable memory, texture desc| N[new read-only texture] --> R
    R -->|not GPU-written, bytes changed| U[detile with XG layout, upload]
    S70 -->|buffer desc| B[buffer SRV on the buffer over the address]
    S70 -->|unreadable, depth| Z[null SRV]
```

- **Registry** (`GpuTextureRegistry`): textures sorted by console address over the span of their XG layout; lookups
  take no lock. A texture registered over an overlapping range retires the old one; the overlapped textures are one run
  by address, found by binary search, instead of a sort (sorting 15,000 textures per registration kept a loading screen
  busy for seconds a frame, and the game's hang watchdog ended the boot). The textures are two runs sorted by start
  (TextureRanges): a large one rebuilt every 256 registrations and a small one of the textures registered since, the
  only one a registration copies; a retired texture of the large one is flagged until the rebuild. Copying the whole
  array around the run per registration allocated 1.4 GB in w126's 20 s window (81% of the managed allocations): the
  game makes about 250,000 textures over streaming memory it reuses. A page the game maps or unmaps marks only the
  textures over it too, instead of scanning them all.
  A slot-70 Texture2D view that skips a texture's large levels (MostDetailedMip, or the whole part of
  ResourceMinLODClamp) reads a texture of the levels it reads, when those lie at the same bytes (ResidentLevels;
  counted as ViewResident): the game keeps a streamed texture's small levels and packs the next texture over the large
  ones (w179: 1024x1024 textures of 0xab000 bytes 0x4000 apart), so a texture of the whole desc retired its neighbours,
  their views went null and the G-buffer's albedo read 0. The game makes several views of one texture (w180: all its
  levels, then from levels 3 and 4): a view whose levels the texture registered at its address holds reads that one,
  and when a larger one replaces it the held views are written over the larger one from their level, not nulled.
  A view's MostDetailedMip follows the levels in memory (w182's census: 0 to 3 of 9 mips). When the game streams the
  large levels out it packs the next texture inside the old range: the texture there, if views of it are held, is
  shrunk to the levels before the new one (counted as TextureShrunk) and its views are written over the smaller one,
  where the new one used to retire it and the albedo read 0.
  A read-only texture whose views descriptors still hold is never retired by one that starts at another address
  (w186: views of all levels are made at packed addresses too, and 107,000 small textures behind them were retired
  and nulled); the new one's view reads the levels that lie before the first such texture inside its range (counted
  as ViewFitted). One with no views held, or replaced at its own address, is retired as before.
  --trace-views also logs a census of the texture views by levels and outcome (ViewCensus) and, per traced draw, the
  views its material names in the bindless table (MaterialViewTrace).
  Ranges may overlap; a lookup takes the texture that starts last. A texture the CPU maps
  (a Bink plane) is never retired by one that starts before it and ends inside it: in w165/w166 a
  streamed texture's missing large levels retired playing credits videos' chroma planes, their views went null and the
  cards drew green. Of those over the same range (other
  views of the same memory, or a streaming slot reused) the newest keeps its reference until shutdown, since
  descriptors written earlier may still name it (`--kept-aliases <n>`, default 1; it was 2, a second texture of video
  memory per reused slot charged to commit, while a placed texture's heap range stays mapped after release anyway), and older ones are released 30 presents later; any other is
  released 8 presents later (the memory went to something else), and either only once every queue has finished the work
  it had submitted when its grace ended (its shim fences; taken when the grace ends, not only at the retire, so a list
  recorded before the retire and submitted during the grace is waited for too; every texture whose grace ended takes the
  same values at once, as w128 released one texture per GPU latency when only the queue's head took them), so no list
  still on the GPU can sample it; the
  release itself runs outside the registry's lock. The grace
  was 600 and 120 presents without the fences; boot w36 held 4,905 retired textures, their video memory charged to
  commit, when commit reached its limit. Keeping them all was a leak: in the
  opening cutscene the game streams textures through the same memory, about 45,000 were made in 7 minutes, and once
  video memory was full the process grew by 2 to 3 GB every 30 s until the machine ran out.
  Textures over memory the game unmaps (XMem pages unmapped at their GPU address) are counted (`N live over unmapped
  memory` in the texture counters). It is retired once no view record names it (below): the game may map the pages
  again at the same address and read through descriptors it made before.
- **Texture lifetime: views at release** (`ReleasedTextureViews`). Before the registry releases any texture (replaced,
  aged alias, unmapped), every descriptor still holding one of its SRVs or UAVs is written again: over the texture now
  at its address when that one has its shape, format and flags, else as a null view of the same dimension. The handles
  are kept per texture with their descs (`TextureViewHandles`: slot 70, CreateShaderResourceView/UnorderedAccessView,
  GPU-written textures included), and a descriptor copy carries its source's entry, so copies into tables are covered.
  A texture whose views were rewritten waits for the queues' work submitted after the rewrite (its fences), then goes;
  one without views goes at once. A released R32_UINT source's shared-exponent shadow and a depth texture's twins stop
  copying from it. Before this only the unmapped retirement nulled views: every boot lost the device (0x887a0005, DRED
  empty) minutes into the world, and a replay showed heap index 16903 holding a BC7 sRGB SRV over the BC5 texture that
  had taken its address. The log shows `texture release: N released textures had views held, X nulled, Y written over
  the texture replacing them, Z unaccounted` at each power of two, and `texture release: ...` once per kind of view it
  could not account for (with `--check-view-liveness`, a view another path wrote; a shadow; a twin). Limits: a
  descriptor the game rewrites while the release writes it can lose the race; descriptor rings are not tracked.
- **Placed textures** (`PlacedTextureHeaps`; a released texture's range stays mapped, so a stale read the game still
  makes hits memory, as on the console, instead of a freed resource: issue #23): read-only single-sample textures
  are placed in shared 64 MiB default heaps (non-RT/DS textures only, every heap tier) instead of a committed resource
  each; the driver's write-combined system memory grew by about 0.55 MB per committed texture (22,000 textures, 17 GB
  by 275 s of a cold boot). A texture larger than 16 MiB gets a heap of its own. A COM object set as the texture's
  private data gives its range back when the runtime destroys the texture; the registry's grace periods keep the GPU
  off a range before it is reused, and the upload writes the new texture whole before it is read. A shared heap empty for
  60 s goes back to the driver, past one kept for new textures (w36 held 58 heaps, 14.5 GB of commit); the sample line
  gives the heaps' size, the bytes in use and the heaps returned.
- **Slot 133** (`GpuTextures.CreatePlaced`): a committed desktop texture in its home state ([Barriers](#barriers)).
  With ALLOW_RENDER_TARGET, ALLOW_DEPTH_STENCIL or ALLOW_UNORDERED_ACCESS it is GPU-written and never filled from
  memory; otherwise it is filled at creation.
  Its texels reach the game's memory only at a Map of a one-row target (`MapReadback`, off with `--no-map-readback`):
  the game reads its exposure statistics from a 1x1 and a 5x1 RGBA32F target that way, once a frame; the row is written
  at offset 0 (facts after Leonida). A target's first Map waits for the GPU to finish all submitted work and reads the
  row back then; every Map also starts a copy on a private queue that waits on the GPU for the work submitted so far
  (`AsyncMapReadback`), and later Maps write the row of the last finished copy without a wait, one Map older (a wait at every Map
  drained the GPU once a frame).
- **Slot 70, replaced textures**: a view of a GPU-written texture's extent whose address a newer GPU-written texture of another shape took reads the replaced one (retired or kept, counted as ViewResolvedReplaced), not a null view: the game keeps drawing into it through its old depth views (w120c: format-53 shadow pages re-made at other sizes). A retired texture whose depth view was bound, or which a view found, within its grace is kept another grace.
- **Slot 70** (`AddressShaderViews`): the registered texture at the view's address with the same extent and format
  (a GPU-written one with the same extent, whatever its format); else, when every byte of the desc's XG layout is
  readable, a new texture without RT/DS/UAV flags in PIXEL | NON_PIXEL_SHADER_RESOURCE, in the view's format when its
  element size equals the resource's. The SRV takes the view's format on a typeless texture and the texture's own
  otherwise (an invalid SRV desc removes the device). A view whose format another member of the texture's family would
  take (UNORM_SRGB on a UNORM target: the sRGB decode lost; UINT on UNORM or FLOAT: the integer reading lost) or one of
  another family (an alias of its bytes) is counted (`ViewCastLost`, `ViewReinterpretLost`) and each pair of formats
  named once. `--typeless-targets` (off by default, `TypelessTargets`) makes GPU-written R8G8B8A8, B8G8R8A8,
  B8G8R8X8 and R8 UNORM textures in their TYPELESS format so such views keep the game's member; a view the game makes
  without a desc on one gets the UNORM whole-resource desc. Always, whatever the option: an sRGB R8G8B8A8, B8G8R8A8 or B8G8R8X8
  texture with ALLOW_UNORDERED_ACCESS (the G-buffer albedo, which CS_2GBufFixupAndClearTemp writes through a UAV) is made
  typeless, as the desktop takes no sRGB UAV: its UAVs are UNORM (the same bits stored, as on the console), its RTVs
  and SRVs sRGB, also those made without a desc.
- **Upload** (`GpuTextureUploader`): every subresource detiled by `XgCopier.From` into an upload buffer at the
  desktop's copyable footprint, copied on a private direct queue between transitions out of and back into the
  texture's state. The CPU does not wait: an upload takes one of 16 slots (list, allocator, upload buffer, a reference
  to the texture) and waits only for that slot's previous upload, and every game ExecuteCommandLists first has its
  queue wait on the GPU for the uploads before it. A slot keeps its texture alive until its copy is done, so a texture
  retired and released right after a fill is not freed under the copy. Only taking a slot and submitting its copy hold the uploader's lock: the wait for the slot's previous copy, the detile into its upload buffer and the recording of its list run on the filling thread (w125's game thread spent a tenth of its samples waiting for the lock while another fill waited for a GPU copy under it), so fills from several threads (the refresh worker's settle, the frame's check of CPU-mapped textures) detile at once, and a slot being filled is busy for the others. Waiting for each upload on the game's threads
  cost a fifth of a frame after the story load. The upload buffer is system memory, the GPU's non-local segment, whose
  budget is half the machine's physical memory (16.3 GB on a 32 GB machine), and the heaps over the game's XMem
  sections take from the same budget: the address map opens one over every mapped page's section
  ([d3d12x-shim.md](d3d12x-shim.md)), about 6.2 GiB for the game's largest. On a 16 GB machine that left no room for
  the upload buffer, whose creation then threw on the game's thread and ended the process (0xE0434352, issue #13). A
  fill the desktop refuses, or whose slot does not come free, now fails without an exception: the texture keeps what
  it held (zeros when new) until its next refresh point, the counters count `UploadFailed` and the first eight are
  logged with the reason. The failed slot is dropped and the next fill on it makes a new one.
- **Refresh points**: creation, every slot-70 view of the texture, and the first ExecuteCommandLists after memory
  under it changed behind the CPU (`GpuTextures.MarkWritten`, counted as `Written` and `WrittenRefreshed`): a
  DirectStorage request writing its physical pages or its memory, or a page mapped under it. The game makes a
  streamed texture and its views before the mips arrive, so the view's fill found the memory empty or unmapped
  (`UploadUnreadable`) and the material textures stayed black (w105). A 64-bit hash of the bytes skips unchanged
  memory. A fill whose console layout does not fit the desktop texture counts as `UploadRefused` (logged eight times).
- **Written textures refresh incrementally** (`TextureRefreshWorker`): a write marks the 64 KiB pages it touched; a
  background thread reads those pages, compares each with its hash from the last upload, and uploads only the
  subresources (mips, slices) a changed page lies in (`XgSubresourceSpans`, counted as `UploadPartial`). A
  submission takes what is left on half the logical processors (`SettleThreads`; one thread took up to 16.8 s a frame
  through a loading screen, past the game's hang watchdog) and waits for refreshes in progress, so a texture written
  before it is current. A
  texture never filled is still filled whole. w109's whole-texture refresh on the submitting thread cost 19 ms a frame.
- **Off the submitting threads** (default): a submission only wakes the refresh worker; the worker's threads take the
  written, view-checked and CPU-mapped textures (the frame check queues those too, checked page by page) and their
  uploads reach the GPU at most a frame later. `--texture-refresh-wait` makes every submission take the queue and
  wait, as before (w113: 59-124 ms of the submit path a frame). With `--frame-log` a second line splits the refresh:
  read+hash, upload, submissions' waits, textures written and watched, MB read and uploaded.
- **A slot-70 view of a registered texture** (`GpuTextures.RefreshForView`) marks all its pages for that worker instead
  of reading and hashing the texture on the game's thread: the CPU may have written its memory, which nothing
  reports, so every page is compared with its hash, off the thread, before the next submission. The first view of
  a texture in a frame queues the check (`ViewCheckQueued`); later ones that frame cost nothing (`ViewCheckSkipped`),
  so bytes the CPU writes between two views of one frame are taken at the next frame's view. CPU-mapped textures are
  left to the frame check.
- **Textures over unmapped memory** are retired once no view record names one of their views (default; `--keep-unmapped-textures`
  keeps them): unmapped for 120 presents and unnamed for 60. Each texture's view handles are noted where views are
  written (slot 70, CreateShaderResourceView) and copied, and forgotten when a handle is written anew
  (`TextureViewHandles`); `WindowRecordIndices` counts the records naming each heap index. A retired texture's views
  still at their handles become null views of the same dimension first (`ViewNulled`), so a record naming one later
  reads zeros, as the console reads unmapped memory. Without a mirrored window (a descriptor ring) none is retired.
- **Heap slack and kept aliases**: shared texture heaps are 64 MiB (256 before) and a texture goes into the fullest
  heap with room, so the emptier ones drain and go back (checked once a frame); w111b kept 2 to 3 GB of its 12 GB of
  heaps unused and returned none. Retired textures kept over their range for older descriptors stay within 512 MiB
  (`GpuTextureRegistry.KeptAliasBytes`); past it the oldest are released after their grace. The sample line's commit
  by category splits the placed heaps into used bytes, textures over unmapped memory and kept aliases, and names the
  upload buffers.
- **Views over memory never mapped** (`ViewCreatedUnmapped`) make textures only within `--unmapped-view-budget` (MiB,
  default 1024) of live such textures: a texture stops counting when a page under it is mapped or it is released.
  Past the budget such a view is a null descriptor (`ViewUnmappedOverBudget`). They count as over unmapped memory in
  the summary. w110/w111b made 134k-227k of them; the placed heaps
  grew to 12 GB against the game's 7 GB of physical pages. The texture counters line ends with their live bytes, the
  bytes of the retired textures kept over their range, and the uploader's upload buffers (one past 32 MiB is not kept).
- **Textures in XMem reservations** are read page by page (`GameMemorySource.Gather`, `UploadGathered`): each 64 KiB
  page from its CPU range or, when the game mapped it at the GPU-only alias itself, from there; zeros for a page mapped
  nowhere (a mip not streamed in). The whole-range read refused every streamed texture with one unmapped page (w108:
  `UploadUnreadable` 32,415 after 28,366 refreshes). A slot-70 view over such memory gets its texture even before a
  page is mapped (`ViewCreatedUnmapped`) instead of a null descriptor that stayed null.
- **CPU-mapped textures** (`GpuTextures.Watch`): a slot-133 texture the game maps (resource Map returns its memory)
  is written by the CPU whenever it likes; Bink decodes every video frame into its Y, Cr and Cb planes (1920x1080
  and 3840x2160 R8, mapped once). Such textures are checked once a frame, at the first ExecuteCommandLists after a
  present, and uploaded when the hash changed. Before this the planes kept the zeros of their creation. A check refreshes them on the refresh worker's thread budget (half the logical processors), each read and hashed on its own thread and the uploads in turn: one after another on the submitting thread they took up to tens of ms of every w109 world frame before its first submission. Watched textures the registry retired are no longer walked.
- **GPU copies into a texture** (list slots 85, 86, `TextureCopies`) write only the desktop texture; on the console
  they write its memory. Such a texture is no longer refreshed from memory (`GpuTexture.CopiedInto`, counted as
  `UploadKeptCopy`), as victory-gta6 does. The 2048x2048 A8 glyph cache the controls hint samples (`FText`) is mapped,
  so the frame check re-uploads its memory whenever the CPU writes it; glyphs a copy had put there would vanish, which
  fits the missing letters ("M d" for "Move", *inferred*: the copies into it are not logged).
- **Buffer views** (`AddressBufferViews`): a slot-70 view with a buffer desc (or a texture desc without a format) is
  the game's desktop buffer SRV desc on the desktop buffer over the address (`XboxGameMemoryBuffers.TryFind`), its
  first element moved by the address's offset in that buffer; an address outside known memory, off the element size
  or past the buffer's end gets a null view.
- **Readability** (`GameMemorySource`): in an XMem reservation every 64 KiB page of the span must be mapped; elsewhere
  every byte must be committed and readable: an allocation committed in full answers at once (no VirtualQuery,
  which takes 4 ms in the game's heap). Anything else gets no texture.

### Converted once

Convert-once (`TextureConversion`, on by default; `--no-texture-convert-once` turns it off) replaces the view check for read-only textures over XMem
pages. A texture is either converted (filled when made, refreshed only when a write is reported or caught) or polled
(the paths above), and the class decides every change with a reason (`TextureFillReason`). The writes it follows:

- **DirectStorage**: a write into a frame is reported at every address the frame is mapped at (before, only the last).
  In w481's census 4,264 of the 4,265 blocks whose texture bytes changed unreported had been written by DirectStorage,
  and its guards saw no game CPU write in 382 of the 383 that were guarded.
- **Pages mapped** under the texture, as before.
- **CPU writes**: write guards (`WriteGuards`). Each page of the texture is made read-only at its game address (a second
  view of a section whose store view the GPU imports: VirtualProtect works there and the GPU is unaffected) before its
  bytes are read. The first write raises an access violation that a native stub at the head of the fault handler
  takes: any write fault in the guarded range makes the page read-write, is noted and continues. It used to require the
  page's bit in a bitmap, and an arming that raced a disarm of the same page left pages read-only without it: the game
  died on a write into its own heap 80 to 90 s into the intro (w526, w580, w963, issue #64). Arming and disarming are
  serialized now, and a drain counts a hit without a bit (`without a bit` in the sample line). The bit stays set, so two threads writing the page at once both take the fault (w482 lost the game when the first
  cleared it). Drains (at every submission and on the refresh worker) arm the page again before marking it written,
  when a converted texture is still over it, so a later write faults again and one in between is in the bytes the
  refresh reads. Arming a page still read-only costs nothing: every VirtualProtect stalls all cores for its TLB flush.
  A page written 16 times is no longer guarded (the CPU writes data sharing it) and its textures are polled
  (`CpuWrites`). Reads cost nothing. In w481 the game's CPU wrote 133 of 32,465 guarded texture blocks.
- **CPU-mapped textures** (resource Map: video planes, glyph caches; 360 in the prologue, and the largest part of the
  refresh's reads: about 1.2 GB per frame-log window in w483) are converted too: the frame check skips one that no
  guard saw written since its last refresh (`WatchedGuarded`), and refreshes one that was, still on the submitting
  thread (the worker leaves their marks to it).

- **CPU-mapped textures outside XMem pages** (a glyph cache, small tables) are read at the frame check only when write
  watch saw a page of them written since the last check (`WatchedUnwritten` otherwise): the game's commits are made
  with MEM_WRITE_WATCH while convert-once is on, and textures sharing a page are asked in one read-and-reset of their pages.
- **Video planes detiled on the GPU** (`GpuDetiles`, on by default; `--no-gpu-detile` turns it off): a CPU-mapped
  texture whose frame check uploaded new bytes twice in a row is a stream from then on. At each frame check the GPU
  reads its pages where the address map has them (`GameMemoryViews.Locate`, runs of pages joined per view), a compute
  program places each dword at its texel (the block swizzle turned round) in a scratch buffer in video memory, and a
  copy puts that in the texture, on the uploader's queue, which the game's submissions wait for. The CPU no longer
  reads, hashes, detiles or uploads the plane (about 6 MB a frame for a 1080p video). Every 64 checks a stream is
  checked twice on the CPU; one that did not change stops being a stream. The program takes 2D textures of one mip
  and one slice, linear or block-swizzled with 1- to 16-byte elements; anything else, or a page outside the map,
  stays on the CPU. The sample line counts the fills (`GPU detiles: ...`).
- **One upload a frame**: a partial refresh of a texture already uploaded by one in this frame waits for the next,
  its marks kept (`UploadDeferred`), so a stream written in chunks costs one upload a frame.

Uploads by cause are on the sample line with or without the option (`TextureRefreshCauses`): in w486 (the option off,
prologue to the first world frames) reported writes caused 21.3 GB of partial uploads, the frame checks of CPU-mapped
textures 10.3 GB, view checks 2.6 GB, whole fills 16.9 GB, and 21,800 partial uploads re-sent a texture already
uploaded that frame.

Measured, prologue save to the Move around prompt, same build, folder and warm cache (RTX 4090, w801 with the option,
w802 without; both captured at the prompt with the same scene and textures):

| | w802 (view checks) | w801 (converted once) |
|---|---|---|
| view checks queued | 115,756 | 684 |
| texture bytes read and hashed | 131.7 GB, 38.7 s | 73.9 GB, 21.0 s |
| texture bytes uploaded | 53.8 GB (upload time 473 s) | 49.6 GB (510 s) |
| partial uploads of a texture already uploaded that frame | 23,072 | 0 (43,407 held to the next frame) |
| presents at 183 s | 1,537 | 1,638 |

Upload work a frame (sum over the refresh threads; frames by bucket, `TextureUploadFrames` on the sample line), to the
same prompt: without the option (w804) 254 of 1,571 frames had 256 ms or more and the worst 6.8 s; with it 291 of 1,578
(w803, worst 9.6 s), and 294 (w805) with held refreshes spread at 32 MiB a frame, so spreading is not the cure; the
difference is within what one boot a side can tell. Presents at 183 s: 1,570 without, 1,576 and 1,610 with.

The CPU-mapped textures still cost 9.6 GB of uploads: the video planes are rewritten every frame, so they are given
up (6,649 textures polled for `CpuWrites`) and checked every frame as before.

Polled instead: textures in memory the game commits itself (imported in place, where VirtualProtect is refused),
GPU-written ones, those a GPU write the lists name reaches (a copy, a UAV view, a bottom-of-pipe write), one with a page
it cannot guard or gave up guarding, and one the self-check catches twice. The self-check reads
16 pages of converted textures every 50 ms or less (round robin) on the refresh worker and compares them with their
hashes at upload: new bytes with no write waiting refresh the texture and make it suspect; a suspect one found so again
is polled. `--texture-state-dump <file>@<present>` writes every texture's state.

The kernel's writes do not fault: a guarded page a file read would write fails the read (ERROR_NOACCESS). With the
option the game's ReadFile and ReadFileEx pass through `KernelWriteShims`, which first make the buffer's guarded pages
writable and the textures over them polled (`KernelWrite`); a read that still fails so is warned once. Other system
calls that write game memory are not covered; DirectStorage writes through the store's views.

### Trade-offs and limits

- Change detection is explicit (creation, slot 70, a frame check of mapped textures), not watched: `MEM_WRITE_WATCH` does not apply to mapped
  views, and guard-page tracking would fault on every streamed page. CPU writes after the last view of a texture
  are not seen.
- Uploads run on their own queue and do not wait for the game's queues: a texture the GPU is reading in flight is
  overwritten without ordering.
- A descriptor that still names a released texture after its grace period, and is sampled, reads a released resource;
  the game rewrites its views when it reuses memory, so none has been seen.
- A texture the game mapped once stays checked every frame (a hash of its bytes); 12 in the intro video.
- XG layout spans larger than the game's own (128x1 A8 with 4 KB swizzle: 0x2000 computed, views 0x1000 apart)
  make neighbours retire each other.
- Depth-stencil (two-plane) textures are not uploaded; a slot-70 view of a desktop depth-format texture is null.
- GPU-written textures are not copied back to game memory; CPU reads of render targets see stale bytes, and
  resource Map on a slot-133 texture fails (default heap).

## Samplers

Slot 61 takes a 0x6c-byte desc (`ConsoleSamplerDescription`), filled by the game's only caller (0x1412B96B0, after
zeroing it) from a 0x2c-byte sampler state; `ConsoleSamplers` writes the desktop D3D12_SAMPLER_DESC.

| Offset | Field | Source in the game's sampler state | Desktop |
|---|---|---|---|
| 0x00 | 0 | | |
| 0x04 | mag filter | flags & 0x4 ? 1 : 2; 3 when flags & 0x40 | 1 point, 2 linear, 3 anisotropic |
| 0x08 | min filter | flags & 0x10 ? 1 : 2; 3 when flags & 0x40 | as above |
| 0x0C | mip filter | flags & 0x1 ? 2 : 1 | |
| 0x10 | unknown | flags & 0x4 ? 2 : 1 | not used |
| 0x14 | filter mode | table 0x146172FA0 [flags >> 7] | 1 MINIMUM, 2 MAXIMUM reduction |
| 0x18, 0x1C, 0x20 | address U, V, W | bytes 1, 2, 3 | D3D12_TEXTURE_ADDRESS_MODE, WRAP when out of range |
| 0x24, 0x28 | min, max LOD | floats at +0x1C | |
| 0x30 | mip LOD bias | float at +0x4 | |
| 0x34 | max anisotropy | byte 8 & 0x1F | clamped to 1..16 |
| 0x40 | comparison | byte 9 when flags & 0x80, else 1 (NEVER) | not NEVER: comparison reduction |
| 0x44 | border color | 4 floats at +0xC | |

The flags are the word at +0xA of the game's state.

## Barriers

Slots 127 and 133 take a D3D12_BARRIER_LAYOUT (3 UNORDERED_ACCESS and 6 SHADER_RESOURCE in the boot). The game's
barriers are enhanced barriers, flushed through list slot 146 ([d3d12x-shim.md](d3d12x-shim.md#command-list)); it
writes no barrier packet inline. It clears render targets it created in UNORDERED_ACCESS and draws to one created in
SHADER_RESOURCE. Code: `src/FiveStar.Loader/Shims/D3D12X/States`.

- **Home state.** Every desktop resource is created in, and rests between command lists in, a legacy state recorded on
  its wrapper (`ResourceStates`): textures with ALLOW_DEPTH_STENCIL in DEPTH_WRITE, with ALLOW_RENDER_TARGET in
  RENDER_TARGET, with ALLOW_UNORDERED_ACCESS in UNORDERED_ACCESS; other textures in the state the game asks for
  (layouts through `BarrierLayouts`), COMMON when that is a write state without its flag; buffers as asked (COMMON
  on game memory, promoting and decaying implicitly).
- **List slot 26** (ResourceBarrier, desktop D3D12_RESOURCE_BARRIER array, *inferred*). A transition of a texture the
  shim created goes from the state the texture is in on this list (home, or where an earlier barrier moved it) to the
  game's after-state; the game's before-state is ignored. Buffer transitions become UAV barriers. Resources the shim
  did not create keep the game's states. Aliasing and UAV barriers pass with resources unwrapped. Split barriers:
  the end half transitions.
- **List slot 146** (Barrier, D3D12_BARRIER_GROUP array) becomes the same legacy barriers: a texture barrier that
  changes the layout moves the texture to the state of its LayoutAfter (`BarrierLayouts`, the DIRECT_QUEUE_ and
  COMPUTE_QUEUE_ layouts included) as slot 26 does; one that keeps the layout is a UAV barrier when either access has
  UNORDERED_ACCESS, else nothing; LayoutAfter UNDEFINED is nothing. A buffer barrier is a UAV barrier on the buffer,
  a group of global barriers one UAV barrier on every resource (null resource).
- **Close (list slot 9)** moves every texture the list moved back home, so lists execute in any order.
- **Present** copies the plane from its home state to COPY_SOURCE and back.
- Barriers are legacy ResourceBarrier calls. Desktop enhanced barriers would need resources created with layouts:
  the debug layer refuses them on a texture created with a legacy state unless it is in COMMON at the list boundary
  (error #1350). A 45 s boot under the debug layer reports no barrier or resource-state error.

Without the debug layer's GPU-based validation a texture written as a UAV while resting in RENDER_TARGET (a render
target the game also writes from compute) is not reported; the GPU may then see stale compression.

## Depth formats

The console's D16_UNORM_S8_UINT (118) and its plane views R16_UNORM_X8_TYPELESS (119) and X16_TYPELESS_G8_UINT
(120) have no desktop form (`DepthFormats`, `DepthViewDescriptions`):

| Console | Resource | DSV, clear value, pipeline DSVFormat | SRV |
|---|---|---|---|
| 118 | R32G8X24_TYPELESS (19) | D32_FLOAT_S8X24_UINT (20) | R32_FLOAT_X8X24_TYPELESS (21) |
| 119 | 19 | unchanged | 21 |
| 120 | 19 | unchanged | X32_TYPELESS_G8X24_UINT (22) |

A null-desc DSV or SRV of a resource in format 19 gets the whole-resource 2D (array) view in 20 or 21; slot-70 views
take the SRV column.

## Render-target formats

The console renders to 16-bit color formats a desktop GPU may lack (TargetFormats, FormatSupport; on the RTX test
machine B4G4R4A4_UNORM has no render-target support and B5G5R5A1_UNORM no typed UAV). When CheckFeatureSupport reports
either missing for B5G6R5_UNORM (85), B5G5R5A1_UNORM (86) or B4G4R4A4_UNORM (115), every texture of that format with
ALLOW_RENDER_TARGET or ALLOW_UNORDERED_ACCESS is made R8G8B8A8_UNORM (28), and the rest follows:

| Where | Answer |
|---|---|
| Allocation info (slots 25, 108) | the console format without ALLOW_RENDER_TARGET: the console format's footprint (B4G4R4A4: 2 bytes a texel), which the game lays out its memory with; the desktop texture is committed apart (slots 27, 127, 133) |
| Resource creation (27, 29, 30, 127, 133) and clear values | the substitute |
| RTV, UAV, SRV descs (18 to 20) in the console format on such a texture | the substitute (TargetViewDescriptions); slot-70 views take the texture's format |
| Pipeline RTVFormats | the substitute, by the same check, so pipelines and targets agree |
| A texture read from memory (no RT/UAV flag, slot 70) | the console format, filled from the game's bytes |
| Copyable footprints (38) | the substitute's (copies go to the desktop texture) |

Shaders read the same normalized RGBA; values keep 8 bits where the console stores 4 or 5, so blends and repeated
writes are not quantized as on the console. A view of a substituted B5G6R5 texture reads alpha as 1 (component
mapping). A copy between a substituted texture and a texture of the console format read from memory would mix
formats; none was seen.

## Unknown
- Whether list slot 26 is ResourceBarrier (the exe has no call; the FSR DLL's global UAV barrier through it fits).
- How the console treats a texture barrier's subresource range other than all subresources (the shim moves the
  whole texture).
- Whether every GPU-only reservation aliases the CPU reservation before it; only the streaming pair is confirmed.
- The slot-70 view desc's +0x3C (3 or -4 from a texture flag) and the sampler desc's +0x10 and +0x14.
- Whether the game's copy calls should refresh textures without a new view (DirectStorage writes do).
- Slot-70 views over memory outside the XMem reservations that is unreadable stay null descriptors (`ViewNull`).

## Option details

What the loader options of this page do in full; [loader.md](loader.md#running-it) lists every option in one line.

| Option | Meaning |
|---|---|
| `--no-texture-convert-once` | turns off convert-once, on by default since w801/w802 showed the same picture with 684 view checks against 115,756 and 74 against 132 GB of texture bytes read: a read-only texture over XMem pages is converted from the game's bytes when made and again only when its memory is written, instead of being read and hashed at every slot-70 view ([gpu-resources.md](#converted-once)). DirectStorage writes are reported at every address their frames are mapped at; CPU writes fault once on write guards (its pages read-only at the game's address, armed before every read of them); anything it cannot follow (memory the game commits itself, a GPU write the lists name, a page it cannot guard, or the background self-check finding new bytes twice with nothing reported) makes the texture polled as before, logged as `[texture fill] ... converted -> polled, <reason>`. The sample line counts both and the guards (`texture fill: ...`) |
| `--no-gpu-detile` | turns off the GPU detile of CPU-mapped textures that change at every frame check (video planes): by default, after two such checks in a row, the GPU reads the texture from game memory through the address map and writes it, and the CPU no longer reads, hashes, detiles or uploads it; every 64 checks it is checked twice on the CPU, and one that stopped changing goes back to the CPU path ([gpu-resources.md](#converted-once)) |
| `--no-class-depth-bounds` | the tiled lighting keeps its depth EQUAL class test. By default a pipeline of `VS_TiledLighting` with depth on, EQUAL and no depth writes gets GREATER_EQUAL and the depth-bounds test, its floor set before each draw half a step below its class (user SGPR 10) times asfloat(0x37800080), its ceiling 1.0, and the game's bounds put back after: against the depth twin's copy of that float, EQUAL failed for most pixels (the class-0 draw's z tests above 0.0, w210/w211) and a two-sided bounds test failed in whole blocks (w233/w234), so the lighting shaded slivers; EQUAL still blows the frame out after the copy's COPY_SOURCE pass (w422). Every such pipeline, also one built at once or loaded from the cache, gets its floor: without it the test passes every lower class, and the additive SSS resolve (`PS_SSSResolve`, the same vertex program) lit whole 128-pixel tiles of class-0 walls (w385, w421) |
| `--depth-func-override <text=Func;...>` | pipelines whose programs' names hold the text get that depth comparison (Never, Less, Equal, LessEqual, Greater, NotEqual, GreaterEqual, Always) and no stencil test, to show whether the depth or stencil test culls a pass's pixels (TL_PS draws each material class with EQUAL); their pipeline keys change |
| `--no-typed-image-views` | turns typed image views off (integer views read as `float4` again). On by default: image loads, gathers and stores of integer views (UINT/SINT, the stencil plane) go through `uint4`/`int4` declarations chosen by a component class each texture view's record carries in dword 3 ([shader-translation.md](shader-translation.md)); a d16 load of an integer view keeps the low 16 bits; an R9G9B9E5 view of a GPU-written R32_UINT texture (the light targets the game reads back in shared exponent, red only without it) gets class 3 and its loads decode the bits to RGB; part of the program cache identity (off by default) |
| `--trace-shadows` | each R9G9B9E5 shadow's first 6 copies are logged as `[shadows]`: source, shadow, list, present, the states, whether the list's type could record the copy, and what asked for it (a read, or a ray-tracing stand-in's fill, which copies at once); every sample line counts the shadows, their copies and the copies refused (`SharedExponentAliases`) |
| `--shared-exponent-programs <text,...>` | the programs (by name part) whose 2D samples decode and filter shared-exponent light (an R9G9B9E5 view of an R32_UINT texture) themselves; default `indirect_diffuse_lighting~`. A boot that sees a program sample such a record lists it in `shared-exponent-programs.txt` in the program cache, and the next boot adds the list (the filter grows each sample site, so only listed programs take it) |
| `--typeless-targets` | GPU-written R8G8B8A8, B8G8R8A8, B8G8R8X8 and R8 UNORM textures are made typeless, so a view in their sRGB or integer member (the lighting's reads of G-buffer targets) reads as the game asked rather than in the texture's format; views without a desc get the UNORM format (off by default; [gpu-resources.md](#option-details)) |
| `--no-depth-twins` | turns depth twins off (such a UAV is a null view). On by default: a UAV of a depth texture's depth plane (R32_FLOAT of D32 and D32S8, R16_UNORM or R16_UINT of D16, the console's R16_UNORM_X8 of D16S8) or stencil plane (R8_UINT or a stencil plane format), which the desktop refuses, writes a colour twin instead of a null view (R8_UINT for the stencil); before the next draw whose depth-stencil view is that texture, once a pass that binds the twin ran, a full-screen pass copies the twin into its plane (the stencil without SV_StencilRef, which not every GPU has: a clear, then one pass per bit). The tiled lighting draws each material class with depth EQUAL against what it wrote there and reads its material mask from the stencil plane (VIctory's depth twins, facts only). A 16-bit twin goes in as whole steps times asfloat(0x37800080), the float the lighting draws each class at (step / 65535 is another float for 512 steps). The copies follow submission order, not recording order: each list notes which side (the plane, as a depth target, or the twin, through its UAV) it uses before it changes it and how it leaves each, and at ExecuteCommandLists a list that needs a side the lists before it left behind gets a prelude on a direct queue of the loader's own, which the list's queue waits for (so a compute list's first write finds its twin filled from the plane; a plane goes into a twin through a buffer, when they have the same bytes a texel). Within a list the copies are recorded where needed (after the fork of VIctory by Kelvaroq, GPL-3.0-or-later). A prelude reads the twin through a view of its own; an in-list copy through the twin's UAV in the game's heap, skipped (left to the next prelude) once the game wrote another view at that index. The log names the first 32 preludes and every 1000th: `[d3d12_xs] depth twins: prelude N before queue ...: plane->twin|twin->plane (twin, format, depth, size); so far A plane->twin, B twin->plane, C left out`. Needs `--mirror-table-records reach` to find those passes |
