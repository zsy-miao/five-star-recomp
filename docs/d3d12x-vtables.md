# D3D12.X vtables and slots

What the game passes to `d3d12_xs.dll` and which vtable slots it calls, read from `game_scarlett_master.exe`
(addresses at image base 0x140000000), and how the shim answers each. Names marked *inferred* come from argument
shapes, not from a header: the PC GDK ships no D3D12.X headers. Overview: [D3D12.X shim](d3d12x-shim.md).

```mermaid
flowchart LR
  call["game: call vtable + slot × 8"] --> wrap["wrapper<br/>X vtable, desktop object at +8"]
  wrap -->|"listed slot"| thunk["tail-call thunk<br/>slot remapped, args unwrapped"] --> desk["desktop D3D12 method"]
  wrap -->|"handler"| handler["UnmanagedCallersOnly handler"] --> desk
  wrap -->|"anything else"| stub["logged stub<br/>E_NOTIMPL"]
```

## Entry points

| Export | What the game passes | Shim |
|---|---|---|
| `D3D12XboxCreateDevice` (call at 0x1424785b7) | null adapter, the 0x50-byte parameter block below, `riid` = ID3D12Device11 (`5405c344-...`) | `XboxDeviceFactory`: a desktop device on the default adapter, feature level 12_1, wrapped |
| `D3D12ConfigureVirtualMemoryX` (call at 0x141e1cfe0) | a 32-byte block, zero except dword +4 = `ceil(size / 16 GiB) + 2`; `size` is 16 GiB when the console-type query (0x1455deb88) returns 6, else 24 GiB, then reserved with `XMemVirtualAlloc` | logged, S_OK |
| `D3D12SerializeVersionedRootSignature` | flags above 0xFFF (`XboxBvhBuilder.dll` passes 0x3000000) | flags dropped, forwarded; the serializer's message logged on failure |

The device pointer goes to 0x1475df048 and eleven more globals (0x1475deff8 to 0x1475df040, 0x148759d00).

**D3D12XBOX_CREATE_DEVICE_PARAMETERS** (cleared at 0x142478559; field names from ebiten's public Go binding, offsets by
x64 alignment):

| Offset | Field | Value |
|---|---|---|
| 0x00 | Version | 0x00020004 |
| 0x04 | ProcessDebugFlags | 0 |
| 0x08 | GraphicsCommandQueueRingSizeBytes | 0x00100000 (1 MiB) |
| 0x10 | pOffchipTessellationBuffer | 0 |
| 0x18, 0x1C | Graphics/ComputeScratchMemorySizeBytes | 0 |
| 0x20, 0x24 | DisableGeometry/TessellationShaderAllocations | bytes at 0x14a943957, 0x14a943958, set at run time |
| 0x28 | DisableDXR | 1: the game builds with `XboxBvhBuilder.dll` and traverses inline ([raytracing](raytracing.md)) |
| 0x2C | DisableAutomaticDPBBBreakBatchEvents | 0 |
| 0x30, 0x38 | pDXRStackBuffer, DXRStackBufferOverrideSizeBytes | 0 |
| 0x3C | CreateDeviceFlags | 0x20 (bit meaning not public) |
| 0x40, 0x44 | AutoHDRPaperWhiteLevelNits, DisableAutomaticCommandSegmentChaining | 0 |

## Calling convention

| Case | Order |
|---|---|
| Device methods returning a struct (slots 25, 26, 108; calls at 0x14034413f, 0x14247870d, 0x140abfe07) | return buffer in rcx, object in rdx: the reverse of the desktop ABI |
| Resource GetDesc (slot 10, 0x14501f80b) | desktop order |
| AddRef, Release (slots 1, 2) | ordinary vtable calls; the game never touches reference counts |

## Wrappers

Every object the game gets is a wrapper (`XboxObjects`): the D3D12.X vtable pointer, then the desktop object at +8.
All vtables live in one native block (`XboxInterfaceKind`), so a pointer whose vtable lies there is a wrapper.

| Slot kind | Behaviour |
|---|---|
| Listed in `XboxInterfaces` | generated thunk `mov rcx,[rcx+8]; mov rax,[rcx]; jmp [rax+desktop*8]`; struct returns swap rcx/rdx; rdx, r8, r9 that may hold a wrapper are unwrapped first. No managed code runs |
| Handler | `XboxObjects.SetHandler(kind, slot, handler)` binds an `[UnmanagedCallersOnly]` method; `Wrap`, `Unwrap`, `WrapResult` help |
| Anything else | stub, logs its first call as `d3d12_xs.dll!<interface>.X::SlotN` with the caller, returns E_NOTIMPL |
| QueryInterface, Release, GetDevice | the wrapper when the answer is the object itself; frees wrapper and object; the device wrapper |

| Interface | Forwarded slots | Slot map |
|---|---|---|
| Device | 1 to 43 | desktop order; 25, 26, 43 swap; views (18 to 21), 31, 42 unwrap |
| Command queue | 13 to 20 | desktop + 2; Signal and Wait unwrap the fence; 20 (GetDesc) swaps |
| Command allocator | 8 | desktop (*inferred*) |
| Command list | 8 to 25, 50 to 52, 70 | as in the list table; 139 is Reset with a third argument (0x142474cce) |
| Resource | 8 to 14 | desktop |
| Heap, descriptor heap | 8 | GetDesc, swaps |
| Fence | 8 to 10 | desktop (*inferred*); 12 is a handler |
| Query heap, command signature | none past the base slots | |

- Pipeline states (device slots 55, 57, 62, 67, 86) are returned unwrapped ([pipelines](d3d12x-pipelines.md)).
- The device wrapper is 0x20 bytes with byte +0x18 = 1. The game (0x14006ddf5, 0x144d9f5dc, 0x144fd2b7e) and the FSR
  DLL read it before writing a descriptor: non-zero makes them call slot 17 or 24 instead of writing a raw V# or
  copying the record themselves. The shim's records hold desktop indices, so it asks for the calls.
- The command-list wrapper is 4 KiB and zeroed: its write pointer and limits stay 0, so every command the game would
  write inline calls its slot.

## Device slots

A static scan of every function in `.pdata` follows the device from its globals and types each created object by the
IID next to its out-pointer (call sites, not run-time counts). Slots 0 to 43 follow desktop ID3D12Device order; from
44 on the order is the console's.

| Slot | Sites | Method | Evidence / shim |
|---|---|---|---|
| 0 | 1 | QueryInterface | asks for IDXGIDevice |
| 8, 9 | 2, 5 | CreateCommandQueue, CreateCommandAllocator | IIDs |
| 14 | 3 | CreateDescriptorHeap | the shader-visible heaps take title memory ([binding](d3d12x-binding.md#heaps-and-records)) |
| 15 | 10 | GetDescriptorHandleIncrementSize | types 0 to 4 at 0x142478e3d; 4 is console-only, answered 0 |
| 16 | 1 | CreateRootSignature | the parameter layout is kept ([binding](d3d12x-binding.md#root-signatures-and-user-data)) |
| 17 to 21 | 1 each | CreateConstantBufferView ... CreateDepthStencilView | CPU handles translated |
| 24 | 1 | CopyDescriptorsSimple | (1, dest, src, type) |
| 25, 108 | 3, 1 | GetResourceAllocationInfo, ...Info1 (*inferred*) | struct return; console sizes (below) |
| 26 | 3 | GetCustomHeapProperties | struct return, heap types 1 to 3 at start-up |
| 27 | 1 | CreateCommittedResource | |
| 34, 35 | | MakeResident, Evict | S_OK: desktop objects are resident from creation |
| 36, 39, 41 | 1, 1, 5 | CreateFence, CreateQueryHeap, CreateCommandSignature | X-only argument type 0x69 (12 bytes) becomes DISPATCH |
| 48 | 4 | X: create command queue | four compute queues; flags reduced to DISABLE_GPU_TIMEOUT |
| 49 | 1 | X | (0x11F, 1), on OS 10.0.26100.9628 or later |
| 55, 57, 62, 67, 86 | 1 each | X: create pipeline state (five forms) | [pipelines](d3d12x-pipelines.md) |
| 61 | 1 | X: create sampler (*inferred*) | 0x6c-byte desc filled at 0x1412b96b0; a desktop sampler |
| 70 | 6 | X: SRV without a resource (*inferred*) | resource desc + 64-byte view desc (address at +0x28) (0x144ecc800); an SRV on the texture at that address ([GPU resources](gpu-resources.md)) |
| 71 | 2 | X: buffer UAV without a resource | as 70, address of the first element (0x14511f160, 0x140a71de0), about nine a frame; below |
| 73 | 3 | X: create command list | (16-byte desc, allocator, PSO, IID, out) |
| 74 | 1 | X: register a mapped range (*inferred*) | (address, 0x185c0 pages, out) after the streaming range is mapped (0x141e6c2bb); logged, out zeroed |
| 78 to 80 | 1, 3, 3 | X: SetFrameIntervalX, ScheduleFrameEventX, WaitFrameEventX (*inferred*) | [present](d3d12x-present.md#frame-pacing) |
| 81 | 1 | X: GetFrameStatisticsX | once a frame for the token presented four frames earlier (0x142482710); present and display times of plane 0, [present](d3d12x-present.md#frame-statistics) |
| 101 | 1 | X: create state object | |
| 127 | 1 | X: create committed resource (*inferred*) | CreateCommittedResource3 arguments (0x14193e1b4); below |
| 133 | 3 | X: create resource at a GPU address (*inferred*) | a buffer over game memory ([binding](d3d12x-binding.md#game-memory-on-the-gpu)) or a texture by address |

**Slot 71 (buffer UAV at an address).** First element 0, elements = bytes / stride, raw for R32_TYPELESS without a
stride; the handle is in the context's own view heap (0x141c744f0). The view goes to the desktop buffer over that
memory and its record carries the address (`XboxAddressUnorderedViews`). No elements, no writable buffer or clipped to
nothing gives a null view; a handle outside the game's heaps is left alone. Outcomes are counted
(`AddressViewOutcome`); `--address-uavs null|off` for comparison.

## Device objects

| Object | Rule | Why |
|---|---|---|
| Resource descs | flag bits above 0x1FF dropped; console layout (0x100 + XG swizzle mode, set at 0x1403440f7) made UNKNOWN; ALLOW_UNORDERED_ACCESS dropped from a texture when no format of its cast family (`FormatFamilies`) supports typed UAVs; depth loses RT, UAV and simultaneous access | the desktop rejects them (debug error #599 for UAV on depth); a UAV of a texture without the flag becomes a null view. 16-bit render formats: [GPU resources](gpu-resources.md#render-target-formats) |
| Allocation info (25, 108) | a console-layout texture, or an UNKNOWN-layout one (including single-sample RT, depth and UAV textures) gets the XG size and alignment (`ConsoleAllocationSizes`, [xg](xg.md)); buffers and MSAA keep the desktop answer | the game sub-allocates at these sizes in its 2.2 GiB graphics heap and sizes streamed reads by them; the game breaks when a size does not fit 32 bits (0x140344196) |
| Map (8, 9) | a slot-133 resource maps to its own memory; others map on the desktop | 0x145121891 writes a mip at its XG offset |
| Committed resources (127) | created in the initial layout's state (buffers COMMON), heap flags 0; memory from the title's XMemAlloc hook at the XG size (textures) with attributes 0x11808000, freed with the resource | around its two 4K targets (0x14247ad10) the game breaks unless all but 2 MiB of a 64 MiB region was used; desktop padding overran it |
| Command allocators | a list reset on an allocator that backs another recording list records on a spare allocator kept for it (`SpareAllocators`) | the console allows it; the desktop answers E_INVALIDARG and the game breaks at 0x142474ce1 |
| Lists whose Close failed | a new desktop list behind the same wrapper; the failed one is left out of submissions and its bottom-of-pipe writes land from the CPU (`LostListWrites`) | every later Reset of such a list fails |
| Fences (12) | returns a cell holding the completed value, which the game polls (0x144fb0ad0); a mirror thread keeps each cell current | |
| `XboxBvhBuilder.dll` | its constructor builds compute pipelines from console code (device 62); its seven exports: prebuild sizes from the desktop, the rest logged once and skipped | with `--raytracing` its CPU paths run ([raytracing](raytracing.md)) |

Streamed texture sizes come from allocation info: 0x1451fb8f3 sizes a texture through 0x140343e80, stores the size
in 4 KiB units in the streaming table (0x149c3e1d0, 0x38-byte entries), and reads exactly that from the archive
(0x1443c4850); a read ending inside a compressed chunk breaks at 0x144ffd879. Chunk table entries (8 bytes):
compressed offset in 256-byte units (bits 0-25), codec (26-29, 0 = stored), uncompressed offset in 4 KiB units
(30-51), padding after the data (52-63).

## Command queue slots

The queue's own methods sit two slots later than on the desktop (the descriptor heap, also pageable, does not shift).

| Slot | Method | Shim |
|---|---|---|
| 12, 35 | ExecuteCommandLists; 35 is the X form (count, lists, frame object, flags 0 or 3), up to 256 lists | [submission](d3d12x-submission.md) |
| 16 | Signal (*inferred*) | time and value kept on the wrapped fence, then desktop Signal |
| 17 | Wait | a handler, for [queue progress](d3d12x-diagnostics.md#queue-progress) |
| 18 | GetTimestampFrequency (*inferred*) | |
| 23, 24 | X: suspend, resume (*inferred*) | |
| 31 | X: CopyPageMappingsBatchX | `QueuePageMappings` ([physical memory](physical-memory.md#the-streaming-pool)) |
| 32 | X: PresentX (*inferred*) | [present](d3d12x-present.md) |

The per-frame submit is 0x142481e90: slot 35, then slot 32, with device slot 80 between frames.

## Command list slots

Slot 73 asks for desktop ID3D12GraphicsCommandList (`5b160d0f-...`) once and for `c3827890-4024-474c-98cf-645b51dc4874`
elsewhere. The game writes most commands inline as PM4 when the list has room (write pointer +0x18, limits +0x28 and
+0x30) and calls the slot only when it has not; the shim's zeroed wrapper makes every one a call. Slots 32 to 52 are
desktop + 4; two desktop methods are missing between 52 and 61.

| Slot | Desktop | Method | Shim / evidence |
|---|---|---|---|
| 9 | 9 | Close | resource states moved home ([GPU resources](gpu-resources.md#barriers)) |
| 10, 139 | 10 | Reset (139 with a third argument) | clears binding state |
| 12, 13 | 12, 13 | DrawInstanced, DrawIndexedInstanced | user data out ([binding](d3d12x-binding.md)) |
| 20 | 20 | IASetPrimitiveTopology | console topologies made desktop ones ([rectangle lists](#rectangle-lists)) |
| 21 to 24 | 21 to 24 | RSSetViewports, RSSetScissorRects, OMSetBlendFactor, OMSetStencilRef | forwarded |
| 25 | 25 | SetPipelineState | caches PSO state at +0x544; remembered for rectangle lists |
| 26 | 26 | ResourceBarrier (*inferred*) | states |
| 28 to 30 | 52 to 54 | BeginQuery, EndQuery, ResolveQueryData | about twelve occlusion queries a frame (0x1432597f0), resolved once a frame (0x142484330); forwarded with the heap unwrapped (`ListQuerySlots`) |
| 32 | 28 | SetDescriptorHeaps | (2, {main view heap, sampler heap}) at 0x144e4cac2 |
| 33 to 46 | 29 to 42 | root signature, tables, constants, root CBV/SRV/UAV | [binding](d3d12x-binding.md#root-signatures-and-user-data) |
| 47, 48 | 43, 44 | IASetIndexBuffer, IASetVertexBuffers | console address to the desktop buffer (`InputBuffers`); unknown memory unbinds, warned once |
| 50 | 46 | OMSetRenderTargets | |
| 51, 52 | 47, 48 | ClearDepthStencilView (*inferred*), ClearRenderTargetView | |
| 61 | 59 | ExecuteIndirect | 8 sites; [indirect](d3d12x-indirect.md) |
| 62 | | X: CopyMemoryToMemoryX (dst, src, bytes, flags) | CopyBufferRegion between the buffers over game memory |
| 69, 131, 132 | | X: FlushPipelineX, FlushGpuCacheRangeX, FlushShaderCacheRangeX (names from other ports) | a global UAV barrier (`CacheFlushSlots`); in this game 131/132 carry register writes (offset, value, 0, mask) |
| 70 | 62 | OMSetDepthBounds | floats in xmm1, xmm2 |
| 71, 72 | | X: Write32/64BitValueBottomOfPipeX | [submission](d3d12x-submission.md#bottom-of-pipe-writes) |
| 73, 74 | | X: Wait32/64BitValueX | [submission](d3d12x-submission.md#memory-waits) |
| 75, 126 | | X: forced pixel-shader depth order (0x14003281a); RSSetShadingRate (0x140032638) | accepted, not set (`AcceptedHintSlots`): the desktop takes the order from the shader; every rate seen is 0. Another rate warned once |
| 142 | | X: 64-bit sample mask of a pixel quad, 16 bits a pixel (0x1400329e3) | a stipple the desktop has no state for: a draw whose mask keeps the lesser half of the quad is left out (`QuadSampleMasks`; `--draw-all-quad-masks` draws them all) |
| 85, 86 | | X: CopyTextureRegionX, CopyResourceX (desktop arguments + flags) | `TextureCopies`, states moved around the copy |
| 101 | | X: driver hint (2, 1) / (2, 0) around clears | accepted |
| 129 | 79 | DispatchMesh | (groups, 1, 1) (0x14555E640); the skinned batch flush draws directly outside a draw-list walk |
| 146 | | X: Barrier (enhanced) | below |
| 148 | | X: upload allocation (size, alignment) | a 32 MiB mapped ring in the address table (`UploadArena`); `XboxBvhBuilder.dll` only |

**Enhanced barriers (146).** The game queues groups in its graphics context (+0x12780 + 0xA0, at most 256 of 16
bytes) and flushes them through slot 146 (0x1400320e0): 0x1400095e0 adds D3D12_BUFFER_BARRIERs (whole resource),
0x1400097f0 D3D12_TEXTURE_BARRIERs, 1024 of each at most. The exe writes no barrier packet inline.

**List legality.** A compute list names only compute states and a copy list only copy states (`ResourceStates.Legal`);
any other bit fails the desktop Close. A compute list's transition of a render target is left out (warned once).
Barriers leave out write states the resource has no flag for (`ResourceStates.Allowed`).

**Descriptor tables inline.** (dword from the root signature's register table at list +0x144 + index × 4, low dword of
the GPU handle): a table reaches the program as a 32-bit address in one user SGPR. GPU handle = CPU handle + (GPU
start - CPU start) (heap record at 0x1475e7378).

## Console descriptor heaps

D3D12.X takes CPU descriptor memory from the title's `XMemAlloc` hook (`__XMemAllocationHooks__`). Around the main
shader-visible heap (0x141cf3280, 1,245,184 descriptors) the game pushes a hook for allocator id 128, object type 4
and breaks unless slot 9 returns that memory. The game treats it as plain memory, 32 bytes a descriptor:

| Descriptors | Bytes | Use |
|---|---|---|
| 0 to 327,679 | 0 to 0x9FFFFF | persistent views (slots 17 to 24, 70); free list in dword 0 of free descriptors |
| 360,448 on | 0xB00000 on | start of the 0xAE00000-byte slot-133 pool, overlapping the heap's last 0x1B00000 bytes |

Per-draw tables bypass the device: 0x1400321d8 takes room from the context's linear allocator (0x142484aa0),
0x144d9efc0 copies each 32-byte record from the persistent descriptor its binding names. The shim's handling:
[binding](d3d12x-binding.md).

## Rectangle lists

Topology 17 is AMD's rectangle list (hardware 0x11): three vertices a rectangle, the rasterizer adds the fourth.
Every pipeline has topology type triangle, so only slot 20 tells. Passing 17 to the desktop hung the GPU at the next
list; `PrimitiveTopologies` sets it as a triangle list and drops other values the desktop does not define (warned
once). Topologies 6 and 0x13 (quad list) never reach slot 20: the game passes them as 4.

| Step | Where |
|---|---|
| One geometry shader per vertex output signature (PSV0): corner = vertex opposite the longest edge, fourth vertex = neighbours minus corner, a two-triangle strip | `RectangleGeometryShader`; `fivestar shader rect-gs <translated>` writes `rect-gs/gs_<hash>.dxil` (2,191 vertex programs, 211 shaders) |
| Keep each pipeline's description and programs | `RectanglePipelines.Remember` |
| Record pipeline (25) and console topology (20); clear on Reset | `RectangleDraws`, wrapper +0xF00 |
| First draw under 17: queue the variant's build (urgent) and skip the draw; once built, bind it (after any depth-twin copy) | `RectangleDraws.Building`, `BeforeDraw`, `RectanglePipelines.Variant` |
| Another topology: the game's pipeline again | slot 20 |

A pipeline with a mesh or geometry stage, or without its `rect-gs` file, keeps triangles (warned once). Variants are
built on the pipeline threads: built on the game thread, one tiled-lighting variant held a frame for 25 s and the
hang watchdog ended the run.

## Measured

| What | Result |
|---|---|
| Desktop allocation sizes for the graphics heap (RX 7800 XT) | a 2560x1440 depth target 0x1330000 bytes against XG's 0xb40000; the heap held 2050 of its 2199 MB after boot and the story load stopped on a 46 MiB request (0x142219650) |
| Desktop size of a streamed 128x4 R16G16B16A16 texture | 0x2000 bytes against the console's 0x4000; the archive read ended inside a chunk |
| Committed 4K targets at the desktop size (RDNA3) | 0x2010000 bytes each: two overran the game's 64 MiB region |
| Slot 71 views | about nine a frame |

## Options

| Option | Meaning |
|---|---|
| `--address-uavs bound\|null\|off` | slot 71 views: bound (default), null views, or the call does nothing |
| `--draw-all-quad-masks` | a test: draws under a quad sample mask cover every pixel |
| `--output WxH` | the title renders and presents at one of its modes (1280x720, 1664x936, 1920x1080, 2560x1440, 3840x2160): a 5-byte jump at +0x224352b to a stub (`NearStubs`) writes the size into the live settings (+0x204, +0x208), and below 4K the back-buffer pool's all-but-2-MiB check (+0x247af25) is jumped over. Build 1.0.2.1 only (hash and bytes checked). After VIctory-7900XTX's `VICTORY_OUTPUT` (facts only) |

## Unknown

- Device slots 44 to 133 apart from those named; slot 71's open points and slot 74's output; the desc dwords of 48
  and 73; the bits of CreateDeviceFlags (0x20) and the block past 0x48.
- List slots 27, 31, 53 to 60 and above 70 apart from those named; whether 139's third argument is flags.
- The *inferred* slot maps: allocator, resource and fence have no X call site in the census.
- CBVs at 16-byte alignment, which the desktop cannot express; the allocator's slot 9 (callback, context).
- Which rectangle vertex the hardware takes as the corner, how flat attributes and culling apply to it; rectangle
  lists from mesh programs.
