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
through the address map of the buffers the shim placed there ([binding](d3d12x-binding.md#address-map)).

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
  take no lock. The game makes about 250,000 textures over streaming memory it reuses, so a registration touches only
  the run of textures it overlaps (binary search; `TextureRanges` keeps a large sorted run rebuilt every 256
  registrations and a small one of the textures registered since). Ranges may overlap; a lookup takes the texture
  that starts last.

  The game keeps a streamed texture's small levels, which come first, and packs the next texture where the large
  levels were. The rules that follow from that:

  | Case | What the registry does | Counter |
  |---|---|---|
  | A new texture overlaps an older one | the older one is retired, unless a rule below keeps it | |
  | A view skips a texture's large levels (MostDetailedMip, ResourceMinLODClamp) | it reads a texture of only the levels it reads, when those lie at the same bytes (`ResidentLevels`) | ViewResident |
  | Several views of one texture at different levels | a view whose levels the registered texture holds reads that one; when a larger one replaces it the held views are written over the larger one from their level | |
  | A new texture lands inside a read-only one whose views are held | the old one is shrunk to the levels before the new one and its views are written over the smaller one | TextureShrunk |
  | A read-only texture whose views are held, and a new one at another address | never retired by it; the new one's view reads the levels before the first such texture in its range | ViewFitted |
  | A texture the CPU maps (a video plane), and one that starts before it and ends inside it | never retired by it | |
  | Textures over memory the game unmaps | counted (`N live over unmapped memory`); retired once no view record names them (below) | |

  A retired texture is released after a grace period, and only once every queue has finished the work it had
  submitted when the grace ended, so no list still on the GPU can sample it:

  | Retired texture | Released |
  |---|---|
  | the newest over exactly one reused range (`--kept-aliases <n>`, default 1) | at shutdown: descriptors written earlier may still name it |
  | older ones over that range | 30 presents later |
  | any other (the memory went to something else) | 8 presents later |

  The release itself runs outside the registry's lock. `--trace-views` logs a census of the texture views by levels
  and outcome (`ViewCensus`) and, per traced draw, the views its material names (`MaterialViewTrace`).
- **Texture lifetime: views at release** (`ReleasedTextureViews`). Before the registry releases any texture (replaced,
  aged alias, unmapped), every descriptor still holding one of its SRVs or UAVs is written again: over the texture now
  at its address when that one has its shape, format and flags, else as a null view of the same dimension. The handles
  are kept per texture with their descs (`TextureViewHandles`: slot 70, CreateShaderResourceView/UnorderedAccessView,
  GPU-written textures included), and a descriptor copy carries its source's entry, so copies into tables are covered.
  A texture whose views were rewritten waits for the queues' work submitted after the rewrite (its fences), then goes;
  one without views goes at once. A released R32_UINT source's shared-exponent shadow and a depth texture's twins stop
  copying from it. The log shows `texture release: N released textures had views held, X nulled, Y written over
  the texture replacing them, Z unaccounted` at each power of two, and `texture release: ...` once per kind of view it
  could not account for (with `--check-view-liveness`, a view another path wrote; a shadow; a twin). Limits: a
  descriptor the game rewrites while the release writes it can lose the race; descriptor rings are not tracked.
- **Placed textures** (`PlacedTextureHeaps`; a released texture's range stays mapped, so a stale read the game still
  makes hits memory, as on the console, instead of a freed resource: issue #23): read-only single-sample textures
  are placed in shared 64 MiB default heaps (non-RT/DS textures only, every heap tier) instead of a committed resource
  each; the driver's write-combined system memory grew by about 0.55 MB per committed texture. A texture larger than 16 MiB gets a heap of its own. A COM object set as the texture's
  private data gives its range back when the runtime destroys the texture; the registry's grace periods keep the GPU
  off a range before it is reused, and the upload writes the new texture whole before it is read. A shared heap empty for
  60 s goes back to the driver, past one kept for new textures; the sample line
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
- **Slot 70, replaced textures**: a view of a GPU-written texture's extent whose address a newer GPU-written texture of another shape took reads the replaced one (retired or kept, counted as ViewResolvedReplaced), not a null view: the game keeps drawing into it through its old depth views (format-53 shadow pages re-made at other sizes). A retired texture whose depth view was bound, or which a view found, within its grace is kept another grace.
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
  queue wait on the GPU for the uploads before it. A fill on a game thread (a texture made, filled before the game's
  call returns) takes a slot of the game threads' own (slot pools, below), on a second, high-priority queue, so
  it does not wait for a slot behind the refresh worker's uploads (11 s of a load's game-thread time); a later copy of the same texture on the
  shared queue waits on the GPU for that queue's copy (`GpuTexture.GameCopy`), so the two never write it out of order.
  A block-swizzled mip is detiled run by run (`XgDetile`: the elements the swizzle's low x bits keep side by side are
  one copy, each block and row addressed once), split over the thread pool from 4 MiB of rows; element by element it
  took 2 to 3 times as long, seconds for a 5808x5808 atlas. A slot keeps its texture alive until its copy is done, so a texture
  retired and released right after a fill is not freed under the copy. Only taking a slot and submitting its copy hold the uploader's lock: the wait for the slot's previous copy, the detile into its upload buffer and the recording of its list run on the filling thread (a game thread spent a tenth of its samples waiting for the lock while another fill waited for a GPU copy under it), so fills from several threads (the refresh worker's settle, the frame's check of CPU-mapped textures) detile at once, and a slot being filled is busy for the others. Waiting for each upload on the game's threads
  cost a fifth of a frame after the story load. The upload buffer is system memory, the GPU's non-local segment, whose
  budget is half the machine's physical memory (16.3 GB on a 32 GB machine), and the heaps over the game's XMem
  sections take from the same budget: the address map opens one over every mapped page's section
  ([binding](d3d12x-binding.md#game-memory-on-the-gpu)), about 6.2 GiB for the game's largest. On a 16 GB machine that left no room for
  the upload buffer, whose creation then threw on the game's thread and ended the process (0xE0434352, issue #13). A
  fill the desktop refuses, or whose slot does not come free, now fails without an exception: the texture keeps what
  it held (zeros when new) until its next refresh point, the counters count `UploadFailed` and the first eight are
  logged with the reason. The failed slot is dropped and the next fill on it makes a new one.
- **Refresh points**: creation, every slot-70 view of the texture, and the first ExecuteCommandLists after memory
  under it changed behind the CPU (`GpuTextures.MarkWritten`, counted as `Written` and `WrittenRefreshed`): a
  DirectStorage request writing its physical pages or its memory, or a page mapped under it. The game makes a
  streamed texture and its views before the mips arrive, so the view's fill found the memory empty or unmapped
  (`UploadUnreadable`) and the material textures stayed black. A 64-bit hash of the bytes skips unchanged
  memory. A fill whose console layout does not fit the desktop texture counts as `UploadRefused` (logged eight times).
- **Written textures refresh incrementally** (`TextureRefreshWorker`): a write marks the 64 KiB pages it touched; a
  background thread reads those pages, compares each with its hash from the last upload, and uploads only the
  subresources (mips, slices) a changed page lies in (`XgSubresourceSpans`, counted as `UploadPartial`). A
  submission takes what is left on half the logical processors (`SettleThreads`; one thread took up to 16.8 s a frame
  through a loading screen, past the game's hang watchdog) and waits for refreshes in progress, so a texture written
  before it is current. A
  texture never filled is still filled whole. A whole-texture refresh on the submitting thread cost 19 ms a frame.
- **Off the submitting threads** (default): a submission only wakes the refresh worker; the worker's threads take the
  written, view-checked and CPU-mapped textures (the frame check queues those too, checked page by page) and their
  uploads reach the GPU at most a frame later. `--texture-refresh-wait` makes every submission take the queue and
  wait, as before (59-124 ms of the submit path a frame). With `--frame-log` a second line splits the refresh:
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
  heap with room, so the emptier ones drain and go back (checked once a frame); one boot kept 2 to 3 GB of its 12 GB of
  heaps unused and returned none. Retired textures kept over their range for older descriptors stay within 512 MiB
  (`GpuTextureRegistry.KeptAliasBytes`); past it the oldest are released after their grace. The sample line's commit
  by category splits the placed heaps into used bytes, textures over unmapped memory and kept aliases, and names the
  upload buffers.
- **Views over memory never mapped** (`ViewCreatedUnmapped`) make textures only within `--unmapped-view-budget` (MiB,
  default 1024) of live such textures: a texture stops counting when a page under it is mapped or it is released.
  They count as over unmapped memory in the summary. Boots made 134k-227k of them; the placed heaps
  grew to 12 GB against the game's 7 GB of physical pages. The texture counters line ends with their live bytes, the
  deferred views, the bytes of the retired textures kept over their range, and the uploader's upload buffers (one past
  32 MiB is not kept).
- **Deferred views** (`DeferredTextureViews`, `DeferredViewWrites`). Past the budget a view gets no texture
  (`ViewUnmappedOverBudget`) and its descriptor is a null view, which reads the zeros unmapped memory reads on the
  console. It is remembered at its descriptor with the game's descs (`ViewDeferred`); memory mapped or written under it
  makes it due, and the next submission writes the descriptor as the game's call would then
  (`AddressShaderViews.Replay`, `ViewDeferredWritten`): the texture is made, or the one another view made of the same
  memory is taken. A texture made so holds zeros and has every page marked for the refresh worker, which fills it as it
  fills a texture whose pages were just mapped (at most a frame later; filled on the spot, the views of a load that
  wait at once would be uploaded one after another on the submitting thread). Before this such a view stayed null for
  as long as the game kept the descriptor: 0 to 1,007 views of one load, by the timing of its view creation against its
  page mapping.

  | Event | What happens to the deferred view |
  |---|---|
  | The game writes the descriptor anew | forgotten |
  | The descriptor is copied (CopyDescriptors) | the copy waits too, and is written with it |
  | A texture is made at another address whose range reaches it | that texture leaves the memory from the view on (`ViewFitted`), as for a texture whose views are held |
  | A texture of another shape is registered at its address | given up (`ViewDeferredDropped`): the memory went to something else |
  | The memory is unmapped again before the submission | it keeps waiting |

  The game writes descriptors without a lock, so a game write of a handle could land between the late write's removal
  of its view and the descriptor write, and the late view then overwrote the game's. The late write now marks its
  handle and holds a small lock from the removal to the end of the write; the game's write paths (a view written
  anew, a copy) check that handle after their own bookkeeping, which comes before the desktop write (copies included),
  and wait for the lock only when it is theirs. The cost is one read per descriptor write.

  The counters line shows `deferred views: N made, W descriptors waiting (M left null with a page mapped, ...), X
  written once mapped, R written anew by the game first, D given up`; M is 0 unless `--no-deferred-views` (the views
  stay null, for a comparison) is given.

  Measured with the budget at 0 and `--no-deferred-views` (every view over unmapped memory a null view for good;
  prologue save to the Move around prompt, one boot): 16,939 such views of 4x4 to 1024x1024 BC1, BC7, BC5, BC3, BC4
  and BC6H textures (3.0 GB in all), written at 321 descriptors. The game wrote 16,843 of those descriptors anew in
  the same present, before any page was mapped; 96 had memory mapped under them while they waited and stayed null for
  0 to 8 presents more (one 43, one 381) until the game wrote them anew; 2 lost their address to another texture. The
  trace saw no draw read one of them while null, and the prompt's picture and the stability gate were as with the
  textures. So the views the budget refused were not a picture fault there; the deferred write covers the few that
  outlive their mapping. `--trace-views` logs every step of every deferred view (`[deferred view] #n`: its address, bytes, descs and
  present, the page mapped, the write) and the pipelines whose draws read one while it is null, through a table their
  programs reach or, for the deferred-shading draws, through their material (`DeferredViewReads`).
- **Textures in XMem reservations** are read page by page (`GameMemorySource.Gather`, `UploadGathered`): each 64 KiB
  page from its CPU range or, when the game mapped it at the GPU-only alias itself, from there; zeros for a page mapped
  nowhere (a mip not streamed in). The whole-range read refused every streamed texture with one unmapped page
  (`UploadUnreadable` 32,415 after 28,366 refreshes in one boot). A slot-70 view over such memory gets its texture even before a
  page is mapped (`ViewCreatedUnmapped`), or once one is (a deferred view), instead of a null descriptor that stayed null.
- **CPU-mapped textures** (`GpuTextures.Watch`): a slot-133 texture the game maps (resource Map returns its memory)
  is written by the CPU whenever it likes; Bink decodes every video frame into its Y, Cr and Cb planes (1920x1080
  and 3840x2160 R8, mapped once). Such textures are checked once a frame, at the first ExecuteCommandLists after a
  present, and uploaded when the hash changed. Before this the planes kept the zeros of their creation. A check refreshes them on the refresh worker's thread budget (half the logical processors), each read and hashed on its own thread and the uploads in turn: one after another on the submitting thread they took up to tens of ms of every world frame before its first submission. Watched textures the registry retired are no longer walked.
- **GPU copies into a texture** (list slots 85, 86, `TextureCopies`) write only the desktop texture; on the console
  they write its memory. Such a texture is no longer refreshed from memory (`GpuTexture.CopiedInto`, counted as
  `UploadKeptCopy`), as victory-gta6 does. The 2048x2048 A8 glyph cache the controls hint samples (`FText`) is mapped,
  so the frame check re-uploads its memory whenever the CPU writes it; glyphs a copy had put there would vanish, which
  fits the missing letters ("M d" for "Move", *inferred*: the copies into it are not logged).
  Once every page under such a texture has been mapped to another frame since the copy, its memory is the texture
  again: the game moves streamed textures to frames that already hold their texels (`XMemMapPhysicalPagesScatter` at
  the CPU range, `CopyPageMappingsBatchX` at the alias). It is filled from memory whole (`RemappedAfterCopy`) and
  follows its memory until the next copy. Before this, such textures dropped every later mark and kept the zeros of
  their creation; the diner walls drew black.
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
  In one census 4,264 of the 4,265 blocks whose texture bytes changed unreported had been written by DirectStorage,
  and its guards saw no game CPU write in 382 of the 383 that were guarded.
- **Pages mapped** under the texture, as before.
- **CPU writes**: write guards (`WriteGuards`). Each page of the texture is made read-only at its game address (a second
  view of a section whose store view the GPU imports: VirtualProtect works there and the GPU is unaffected) before its
  bytes are read. The first write raises an access violation that a native stub at the head of the fault handler
  takes: any write fault in the guarded range makes the page read-write, is noted and continues. It used to require the
  page's bit in a bitmap, and an arming that raced a disarm of the same page left pages read-only without it: the game
  died on a write into its own heap 80 to 90 s into the intro (issue #64). Arming and disarming are
  serialized now, and a drain counts a hit without a bit (`without a bit` in the sample line). The bit stays set, so two threads writing the page at once both take the fault (the game was lost when the first
  cleared it). Drains (at every submission and on the refresh worker) arm the page again before marking it written,
  when a converted texture is still over it, so a later write faults again and one in between is in the bytes the
  refresh reads. Arming a page still read-only costs nothing: every VirtualProtect stalls all cores for its TLB flush.
  A page written 16 times is no longer guarded (the CPU writes data sharing it) and its textures are polled
  (`CpuWrites`). Reads cost nothing. In one boot the game's CPU wrote 133 of 32,465 guarded texture blocks.
- **CPU-mapped textures** (resource Map: video planes, glyph caches; 360 in the prologue, and the largest part of the
  refresh's reads: about 1.2 GB per frame-log window) are converted too: the frame check skips one that no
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

Uploads by cause are on the sample line with or without the option (`TextureRefreshCauses`): in one boot (the option off,
prologue to the first world frames) reported writes caused 21.3 GB of partial uploads, the frame checks of CPU-mapped
textures 10.3 GB, view checks 2.6 GB, whole fills 16.9 GB, and 21,800 partial uploads re-sent a texture already
uploaded that frame.

Measured, prologue save to the Move around prompt, same build, folder and warm cache (RTX 4090, one boot with the option,
one without; both captured at the prompt with the same scene and textures):

| | view checks | converted once |
|---|---|---|
| view checks queued | 115,756 | 684 |
| texture bytes read and hashed | 131.7 GB, 38.7 s | 73.9 GB, 21.0 s |
| texture bytes uploaded | 53.8 GB (upload time 473 s) | 49.6 GB (510 s) |
| partial uploads of a texture already uploaded that frame | 23,072 | 0 (43,407 held to the next frame) |
| presents at 183 s | 1,537 | 1,638 |

Upload work a frame (sum over the refresh threads; frames by bucket, `TextureUploadFrames` on the sample line), to the
same prompt: without the option 254 of 1,571 frames had 256 ms or more and the worst 6.8 s; with it 291 of 1,578
(worst 9.6 s), and 294 with held refreshes spread at 32 MiB a frame, so spreading is not the cure; the
difference is within what one boot a side can tell. Presents at 183 s: 1,570 without, 1,576 and 1,610 with.

Where a fill's time goes (`TextureUploadProfile` on the sample line, by kind of thread and stage; `--texture-upload-profile
<csv>` writes one row a frame), prologue save to Move around and a walk, same build otherwise (RTX 4090):

| thread time, s | game threads before | after | refresh worker before | after |
|---|---|---|---|---|
| read and hash | 3.4 | 3.4 | 7.1 | 7.5 |
| waiting for a slot | 10.8 | 0.1 | 252.9 | 29.8 |
| waiting for the slot's previous GPU copy | 14.4 | 32.5 | 132.3 | 187.4 |
| detile | 11.8 | 3.9 | 13.4 | 5.6 |
| record and submit | 6.0 | 6.1 | 18.5 | 22.6 |

The game threads fill 17.7 GB whole in a load (textures made for views, and placed ones), the worker refreshes about
21 GB. What is left on the game threads is the GPU: a fill's slot comes free only when its copy has run, and the copies
of a load wait behind the game's own work on the graphics engine, at normal or high priority and on the shared or a
queue of their own alike. Frames past 100 ms had 42.9 s of game-thread fills of 173 s before and 42.7 s of 171 s after.
A copy queue would run them beside the game's work, but takes the textures out of their shader-resource state (a copy
queue transitions nothing), which needs the view textures to rest in COMMON; not done.

**Zero fills.** Of the 18.2 GB the game threads filled when the game made textures (`TextureCreationFills` on the sample
line), 14.1 GB were pages all zero: memory nothing had written yet (DirectStorage delivers the mips afterwards) or mapped
nowhere, and 11.2 GB of those were uploaded again by a refresh when the data landed (10.4 GB of all re-uploads within a
frame). Only 2.1 GB held data that stayed. A fill whose pages are all zero (and the zero fill of a texture whose memory
cannot be read yet) now copies from a zeroed buffer in video memory (`GpuTextureUploader.UploadZeros`): nothing is
detiled, no upload buffer is written or crosses the bus, and the texture holds the same zeros as before. Zero fills take
slots of their own without upload buffers, on the game threads' queue; a copy on either queue waits on the GPU for
the texture's last copy on the other (`GpuTexture.GameCopy`, `SharedCopy`).

Measured on the same load and walk (one boot a side, RTX 4090), game threads:

| thread time, s | before | zero fills |
|---|---|---|
| read and hash | 3.7 | 1.6 |
| detile | 4.3 | 1.4 |
| waiting for the slot's previous GPU copy | 34.1 | 29.7 |
| all stages | 49.8 | 41.2 |

Frames with 256 ms or more of game-thread fills went from 42 to 34, frames with 64 ms or more of upload work from 429
of 1,797 to 377 of 1,716. The CPU's share of a zero fill is gone; the wait for the GPU is not, although these copies
stay inside video memory: the copies wait for their turn on the graphics engine, not for the bus.

**Slot pools.** A slot's allocator can be reset only once its copy has run, so with rings of 4 and of 32 slots the
thread making a texture waited for the copy that had its slot before. The game threads' fills from memory and the zero
fills now take their slots from a pool each (`UploadSlotPool`): any slot whose copy has finished, else a new one within
the pool's caps, else the slot whose copy is oldest, which the fill waits for. Copies, their order and the game
submissions' wait for them on the GPU are the same.

| Pool | Caps | In one load |
|---|---|---|
| game threads' fills from memory | 256 slots, and 256 MiB of upload buffers past the first 4 slots | 256 slots, 73 MiB; 37 fills waited at the cap, 0.2 s |
| zero fills | 512 slots (a list and an allocator each, no buffer) | 121 slots; no fill waited |

A new slot the desktop refuses its upload buffer (system memory, issue #13) is dropped, the fill takes a slot the pool
has and the pool makes no more; all upload buffers together peaked at 245 MiB in that load (`upload buffers ... at
their peak` on the sample line, with the pools). A slot lets its texture go when a later fill finds its copy finished.

Same load and walk again (one boot a side), game threads:

| | zero fills | slot pools |
|---|---|---|
| waiting for the slot's previous GPU copy, s | 29.7 | 1.6 |
| all stages, s | 41.2 | 13.5 |
| frames with 256 ms or more of game-thread fills | 34 | 3 |
| game-thread fills in frames past 100 ms, s | 37.5 of 173.8 | 9.7 of 169.4 |

The frames themselves did not get shorter (507 and 493 past 100 ms; the prompt reached at 185.0 s and 180.3 s, within
what one boot a side tells): the graphics queue was busy 267 ms of a frame with the game's own passes, and the refresh
worker's uploads (22 GB, on the ring of 16) wait for the GPU as before, off the game's threads.

What a copy queue would have to deal with (`creation fills by kind`, `read-only textures` on the sample line): of the
17.8 GB of creation fills 7.1 GB go to 116,379 textures made for views, which the game cannot name in a barrier, and
10.7 GB (10.6 GB of it all zero) to 5,592 textures the game placed; those rest in a read state, and the game named them
in 4,246 barriers (2,522 to COPY_DEST, 1,724 to a read state) and copied into them 3,380 times.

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
barriers are enhanced barriers, flushed through list slot 146 ([vtables](d3d12x-vtables.md#command-list-slots)); it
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

## Depth twins

The console writes depth textures through UAVs (the tiled lighting writes each pixel's material class into the depth
plane and reads its mask from the stencil plane); the desktop refuses a UAV of a depth or stencil plane. `DepthTwins`
gives such a UAV a colour twin instead and keeps the two sides in step. On by default; `--no-depth-twins` makes the
UAV a null view again.

```mermaid
flowchart LR
  uav["UAV of a depth<br/>or stencil plane"] --> twin["colour twin<br/>R32F, R16, R8_UINT"]
  twin -->|"full-screen copy before the<br/>next draw that binds the depth"| plane["depth or<br/>stencil plane"]
  plane -->|"prelude before a list<br/>that needs the other side"| twin
```

| Rule | Detail |
|---|---|
| Which views | the depth plane (R32_FLOAT of D32 and D32S8, R16_UNORM or R16_UINT of D16, the console's R16_UNORM_X8 of D16S8) or the stencil plane (R8_UINT or a stencil plane format) |
| Twin to plane | before the next draw whose depth-stencil view is that texture, once a pass that binds the twin ran; the stencil is copied by a clear and one pass per bit (no SV_StencilRef needed) |
| 16-bit values | go in as whole steps times asfloat(0x37800080), the float the lighting draws each class at |
| Order | copies follow submission order: each list notes which side it uses first and how it leaves each, and a list that needs a side the lists before it left behind gets a prelude on a queue of the loader's own, which the list's queue waits for |
| In-list copies | read the twin through its UAV in the game's heap; skipped (left to the next prelude) once the game wrote another view at that index |
| Log | the first 32 preludes and every 1000th: `[d3d12_xs] depth twins: prelude N ...` with the totals of both directions |

The design follows VIctory's depth twins (facts only); recording the copies within a list where they are needed
follows Kelvaroq's fork of it (GPL-3.0-or-later).

**Class depth bounds.** The tiled lighting draws each material class with depth EQUAL against the value it wrote.
Against the twin's copy of that float EQUAL fails for most pixels, so a pipeline of `VS_TiledLighting` with depth on,
EQUAL and no depth writes gets GREATER_EQUAL and a depth-bounds test: the floor is set before each draw half a step
below its class (user SGPR 10), the ceiling is 1.0, and the game's bounds are put back after.
`--no-class-depth-bounds` keeps EQUAL.

## Options

| Option | Default | Does |
|---|---|---|
| `--no-texture-convert-once` | on | read-only textures over XMem pages are read and hashed at every view again, instead of converted when made and when their memory is written ([Converted once](#converted-once)) |
| `--no-gpu-detile` | on | CPU-mapped textures that change every frame (video planes) are detiled and uploaded by the CPU again, instead of by the GPU from game memory |
| `--texture-upload-profile <csv>` | off | one row a frame: the texture fills' time by kind of thread and stage, the bytes, the game submissions that waited on the GPU for uploads |
| `--no-typed-image-views` | on | integer views read as `float4` again; by default loads, gathers and stores of integer views go through `uint4`/`int4` declarations chosen by the class each view's record carries in dword 3 ([shader-translation.md](shader-translation.md#resources)); part of the program cache identity |
| `--shared-exponent-programs <text,...>` | `indirect_diffuse_lighting~` | the programs whose 2D samples decode and filter R9G9B9E5 light in R32_UINT themselves; a boot that sees another program sample such a record lists it in `shared-exponent-programs.txt` in the program cache for the next boot |
| `--trace-shadows` | off | `[shadows]`: each R9G9B9E5 shadow's first 6 copies with source, list, states and what asked for it (`SharedExponentAliases`) |
| `--typeless-targets` | off | GPU-written R8G8B8A8, B8G8R8A8, B8G8R8X8 and R8 UNORM textures are made typeless, so a view in their sRGB or integer member reads as the game asked |
| `--no-depth-twins`, `--no-class-depth-bounds` | on | [Depth twins](#depth-twins) |
| `--depth-func-override <text=Func;...>` | none | named pipelines get that depth comparison and no stencil test: shows whether the depth or stencil test culls a pass's pixels |
| `--force-cull-none <text>` | none | named pipelines cull no faces: a winding check |
