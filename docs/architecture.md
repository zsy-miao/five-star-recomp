# Architecture

Five Star Recomp runs the game's own x86-64 code in a Windows process and replaces what the console gave it: the
runtime libraries, the graphics API, the GPU programs and the memory model. This page is the map: which project does
what, how one frame travels from the game to the desktop GPU, and where the game's memory lives. Read it first; every
box links to the page with the details.

## Layers

```mermaid
flowchart TD
  cli["fivestar (Cli)<br/>setup, run, tools"]
  formats["Formats<br/>archives, textures, models, audio"]
  shaders["Shaders<br/>decode, translate, compile"]
  graphics["Graphics<br/>root signature, variants, replay"]
  loader["fivestar-loader (Loader)"]
  game["game executable<br/>unchanged x86-64"]
  shims["Shims<br/>GDK, XMem, storage, audio, input"]
  d3d["D3D12.X layer"]
  gpu["desktop D3D12"]
  cli --> formats
  cli --> shaders
  cli -->|"starts"| loader
  loader -->|"maps"| game
  game -->|"imports"| shims
  game -->|"COM vtables"| d3d
  d3d --> shaders
  d3d --> graphics
  d3d --> gpu
```

| Layer | Project | Does | Page |
|---|---|---|---|
| Command | `src/FiveStar.Cli` | `fivestar setup / run / doctor` and one command group per format and tool | [setup](setup.md), [running](running.md) |
| Formats | `src/FiveStar.Formats` | readers for RPF archives, texture pages and BCPack, models, audio, metadata, platform files | [archives](archives.md), [textures](textures.md), [models](models.md), [audio](audio.md), [pso](pso.md) |
| Shaders | `src/FiveStar.Shaders` | decodes the console's GPU machine code, translates it to HLSL, compiles it to DXIL (own backend, dxc as fallback) | [fssm](fssm.md), [shader translation](shader-translation.md), [DXIL backend](dxil-backend.md) |
| Graphics | `src/FiveStar.Graphics` | what translated programs share with the device: the bindless root signature, wave-size variants, dispatch replay | [rendering](rendering.md) |
| Loader | `src/FiveStar.Loader` | maps the PE images, binds imports to shims, runs the game, reports faults | [loader](loader.md), [cpu](cpu.md) |
| Debugger | `src/FiveStar.Debugger` | `fivestar-dbg`: runs the loader under the Win32 debugging API and reports exceptions, stacks and crash dumps | [debugging](debugging.md) |

Inside the loader:

| Part | Folder | Does | Page |
|---|---|---|---|
| Image loading | `Pe`, `Loading`, `Codegen`, `Mods` | map, relocate, bind imports, TLS host, code patches, mod overlay | [loader](loader.md) |
| CPU | `Cpu` | emulates the few AMD-only instructions on other CPUs | [cpu](cpu.md) |
| Runtime shims | `Shims/Gdk`, `Storage`, `Apu`, `Input`, `Network`, `Xg`, `Ffx`, `Bvh` | the console libraries the game imports, as C# | [platform](platform.md), [directstorage](directstorage.md), [audio runtime](audio-runtime.md), [xg](xg.md), [middleware](middleware.md) |
| Title memory | `Shims/XMem*`, `Memory` | physical pages mapped at several addresses, write guards, the memory census | [physical memory](physical-memory.md) |
| D3D12.X layer | `Shims/D3D12X` | the device, queues and lists the game calls, on desktop D3D12 | [D3D12.X shim](d3d12x-shim.md) |
| Binding | `Shims/D3D12X/Binding` | descriptor records, user data, the address map programs read memory through | [binding](d3d12x-binding.md) |
| Resources | `Shims/D3D12X/Resources` | textures converted from console layout, buffers over game memory | [GPU resources](gpu-resources.md) |
| Pipelines | `Shims/D3D12X/Pipelines` | programs made on first use, stand-ins while building, the disk cache | [pipelines](d3d12x-pipelines.md), [pipeline cache](pipeline-cache.md) |
| Present | `Shims/D3D12X/Present` | swap chain, frame pacing, captures | [present](d3d12x-present.md) |
| Diagnostics | `Diagnostics`, `Shims/D3D12X/DebugLayer` | fault reporter, samplers, draw trace, frame dumps, GPU crash dumps | [debugging](debugging.md), [D3D12.X diagnostics](d3d12x-diagnostics.md) |

## One frame

```mermaid
flowchart LR
  record["game threads<br/>record lists"]
  list["list methods<br/>state, bindings"]
  pipe["pipeline<br/>or stand-in"]
  submit["queue submit<br/>split at waits"]
  gpu["desktop queues"]
  mem[("title memory")]
  present["present<br/>pace, capture"]
  record --> list --> submit --> gpu --> present
  list --> pipe
  gpu <-->|"reads and writes"| mem
  record -->|"writes"| mem
  present -->|"frame events"| record
```

1. **Record.** Many game threads each record a command list through vtable calls. A list method translates console
   state to desktop state and notes what the work will read (tables, buffers, indirect arguments).
2. **Pipelines.** A pipeline the game sets is a handle. The first use starts the translation and the driver compile;
   until it is built the draws of that pipeline are skipped (a stand-in), except passes the picture cannot do without,
   which are waited for.
3. **Submit.** The game submits lists to one graphics queue and several compute queues. A list holding a memory wait
   is split there, and the work after the wait is held until the awaited value lands. Nothing is released early by
   default.
4. **Execute.** Translated programs read title memory directly through an address map, at execution time, as the
   console's GPU does. Cells the game polls (fences, frame counters) are written at the end of the GPU work that
   precedes them.
5. **Present.** The frame goes to a flip-model swap chain; frame events pace the game's next frame.

The console orders work across queues only by memory waits and fences, and validates nothing. The rule the layer
follows is therefore: read title data where and when the console would, and never let the game see work as finished
before the desktop GPU finished it.

## Where title memory lives

```mermaid
flowchart LR
  game["game CPU"]
  pages[("XMem pages<br/>system memory")]
  import["buffers placed<br/>over the pages"]
  tex["desktop textures<br/>converted copies"]
  copies["small copies<br/>records, arguments"]
  gpu["desktop GPU"]
  game <--> pages
  pages --- import
  import <--> gpu
  pages -->|"convert on write"| tex --> gpu
  pages -->|"at bind / submit"| copies --> gpu
```

Legend: a plain line is the same memory seen two ways, an arrow is a copy; the table says which data takes which
path and when the copy is made.

One home per byte is the goal: the game's pages are the only copy, and the GPU reads them in place. Copies exist
where the desktop cannot read the console's layout or address directly.

| Data | Written by | Read by | Home today | State |
|---|---|---|---|---|
| Vertex, index, instance, meshlet buffers | CPU, GPU compute | GPU at the draw | the game's pages, imported in place | settled |
| Indirect arguments and counts | GPU culling, CPU | GPU at the draw | a bounded copy made before the draw | being reworked |
| Descriptor table records | CPU, sometimes after recording | programs at execution | a mirrored window, refreshed at bind and at submission | being reworked |
| Per-draw user data | CPU at record | GPU at the draw | a ring of upload blocks | being reworked |
| Textures the CPU writes | CPU, DirectStorage | GPU | a converted desktop texture, refreshed when its pages are written | settled |
| Textures the GPU writes | GPU | GPU | desktop only | settled |
| Small targets the CPU maps (exposure) | GPU | CPU | read back, one frame late | settled |
| Cells written at the end of GPU work | GPU | waits on other queues, CPU polls | the game's pages | being reworked |
| Memory waits | - | queues | a list split plus a desktop queue wait | being reworked |
| Write-combined graphics heap | CPU | GPU | system memory; video memory behind an option | being reworked |

Details: [physical memory](physical-memory.md) for pages and homes, [GPU resources](gpu-resources.md) for textures and
buffers, [binding](d3d12x-binding.md) for records and [submission](d3d12x-submission.md) for waits.

## Where to look

| Question | Page |
|---|---|
| How do I get it running? | [setup](setup.md), [running](running.md) |
| What does the executable import and need? | [exe intake](exe-intake.md), [platform](platform.md) |
| Which loader option does what? | [loader](loader.md#running-it) |
| Keyboard, gamepad, input scripts | [input](input.md) |
| A D3D12.X slot, a record layout, a wait | [vtables](d3d12x-vtables.md), [binding](d3d12x-binding.md), [submission](d3d12x-submission.md), [indirect](d3d12x-indirect.md) |
| A program translates or renders wrongly | [shader translation](shader-translation.md), [wave size](shader-waves.md), [shader commands](shader-commands.md), [shader containers](shader-containers.md), [DXIL backend](dxil-backend.md) |
| A pipeline is slow to build or missing | [pipelines](d3d12x-pipelines.md), [programs on demand](programs-on-demand.md), [disk cache and warm-up](pipeline-disk-cache.md), [the console's cache file](pipeline-cache.md) |
| A texture is wrong or stale | [GPU resources](gpu-resources.md), [textures](textures.md) |
| Ray tracing | [raytracing](raytracing.md), [ray intersection](ray-intersection.md), [stand-ins](rt-stand-ins.md), [BVH builder](bvh-builder.md) |
| Audio | [audio](audio.md), [audio runtime](audio-runtime.md), [xma](xma.md) |
| A crash, a hang, a wrong picture | [debugging](debugging.md), [D3D12.X diagnostics](d3d12x-diagnostics.md) |
| Native AOT, status data | [aot](aot.md), [status](status/README.md) |
| Rules for code and docs | [CONTRIBUTING](../CONTRIBUTING.md) |
