# D3D12.X device shim

The game imports three functions from `d3d12_xs.dll` (`D3D12XboxCreateDevice`, `D3D12ConfigureVirtualMemoryX`,
`D3D12SerializeVersionedRootSignature`); everything else goes through COM vtables on the device and the objects it
creates. The shim answers those calls on a desktop D3D12 device. Facts are read from `game_scarlett_master.exe`
(image base 0x140000000); names marked *inferred* come from argument shapes, since no D3D12.X header is public.
Code: `src/FiveStar.Loader/Shims/D3D12X`.

```mermaid
flowchart LR
  dev["device<br/>XboxDeviceFactory"] -->|"slots 9, 73"| lists["command lists<br/>wrapped, every slot a call"]
  dev -->|"slots 8, 48"| queues["1 direct + 4 compute queues"]
  dev -->|"slot 133"| mem[("game memory<br/>placed buffers")]
  lists -->|"bindings"| bind["user data, records,<br/>address map"]
  lists -->|"ExecuteIndirect"| ind["clamp, gather,<br/>direct records"]
  lists -->|"queue 35"| queues
  queues -->|"memory waits,<br/>bottom-of-pipe writes"| queues
  queues -->|"queue 32"| present["PresentX<br/>swap chain"]
  bind --> mem
  present -->|"frame events 78 to 80"| dev
```

| Page | Covers |
|---|---|
| [Vtables and slots](d3d12x-vtables.md) | entry points, the device parameter block, calling convention, wrappers, every device, queue and list slot, device objects, rectangle lists |
| [Binding](d3d12x-binding.md) | game memory on the GPU, descriptor heaps and records, buffer V#s, the descriptor window, root signatures and user data, the address map |
| [Submission and waits](d3d12x-submission.md) | queues, resubmitted lists, bottom-of-pipe writes, memory waits and list splits, blocks that give way |
| [Indirect execution](d3d12x-indirect.md) | command signatures, the argument clamp, gather and batch, direct records |
| [Present](d3d12x-present.md) | frame pacing, PresentX, the swap chain, the GPU frame throttle |
| [Diagnostics](d3d12x-diagnostics.md) | debug layer, queue progress, breadcrumbs, draw trace and readback aids |
| [Pipelines](d3d12x-pipelines.md) | the five pipeline-state slots, programs on first use, stand-ins |
| [GPU resources](gpu-resources.md) | textures over game memory, barriers and states |

## Startup order

The device is created in one function (0x142478440), after the game registers and shows its own window:

| Step | Call |
|---|---|
| 1 | `D3D12ConfigureVirtualMemoryX` (0x141e1cfe0), then `XMemVirtualAlloc` reserves the GPU virtual range |
| 2 | `D3D12XboxCreateDevice` (0x1424785b7) |
| 3 | on OS 10.0.26100.9628 or later, device slot 49 with (0x11F, 1) |
| 4 | slot 26 for heap types 1 to 3; slot 8 for the direct queue; slot 48 four times for compute queues |
| 5 | slots 9 and 73 create allocators and lists, which record slots 132 and 131 and are closed |

## Folders

| Folder | Holds |
|---|---|
| `Shims/D3D12X` | device factory, wrappers and slot maps, queue methods, waits, splits, indirect execution |
| `Binding` | descriptor heaps, records, window, user data, address map |
| `Resources` | textures and buffers over game memory ([GPU resources](gpu-resources.md)) |
| `Pipelines` | pipeline states, rectangle-list variants ([pipelines](d3d12x-pipelines.md)) |
| `States` | resource states, barriers, cache flushes |
| `Present` | swap chain, frame pacer, throttle, scaler |
| `DebugLayer` | breadcrumbs, draw trace, probes, readbacks |
