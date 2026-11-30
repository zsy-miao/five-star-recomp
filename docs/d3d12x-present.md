# D3D12.X present and frame pacing

How the game's frame events (device slots 78 to 80), its frame statistics (device slot 81) and PresentX (queue slot 32)
run on a flip-model swap chain.
Code: `src/FiveStar.Loader/Shims/D3D12X/Present`. Overview: [D3D12.X shim](d3d12x-shim.md).

```mermaid
flowchart LR
  main["main loop<br/>device 80: wait for origin"] --> pacer["FramePacer<br/>timer grid, tokens"]
  render["render thread<br/>device 80: event 2 of frame - 2"] --> pacer
  render --> px["queue 32: PresentX<br/>plane, token"]
  px --> throttle["GpuFrameThrottle<br/>GPU two presents back"]
  throttle --> rec["PresentRecorder<br/>copy or scale plane"]
  rec --> swap["swap chain<br/>FLIP_DISCARD, 3 buffers"]
```

## Frame pacing

At device creation (0x142478dc2) and when a frame record changes its rate (0x142482780), 0x14247ab10 picks a refresh
divider (refresh / target, 1 to 4) and calls slot 78 with an interval from 0x1461ece60 and period 3, then slot 79
(type 0, offset); creation also schedules type 2 at offset 0. Each of 16 frame records (0x1475de4b0, 0x90 bytes)
holds a target rate (+0x1C) and a mode (+0x20); only in mode 2 (vsync-locked) does the main loop wait for the origin.
The 30 fps cap is the game's own. The engine measures its frame time (*inferred*: the timestep code is not traced).

| Refresh | Intervals (µs) by divider |
|---|---|
| 60 Hz | 16667, 16667, 33333, 50000, 66667 |
| 120 Hz | 8333, 8333, 16667, 25000, 33333 |

| Slot 80 site | Arguments | Use (*inferred*) |
|---|---|---|
| 0x142484637 | (0, INFINITE, null, 0, &token = 0) | main loop waits for the next frame origin and gets its token (vsync-locked mode only) |
| 0x142482448 | (0, 0, null, 2, &0x1475e0e88) | render thread takes the current token without waiting |
| 0x142482405 | (2, INFINITE, null, 0, &token) | before a present, wait for event 2 of that frame's token |

The token (0x1475e0e88) is queue slot 35's frame object and every plane's first field.

**FramePacer (78 to 80).** Origins every interval from the last interval change; token k at origin k; event type t
at origin + its slot-79 offset.

| Wait | Returns |
|---|---|
| type 0 with flag 2 or timeout 0 | the current token at once |
| type 0, blocking | sleeps (high-resolution waitable timer) to the next origin, returns its token |
| another type with a token | once that frame's event passed |
| finite timeout ends first | S_FALSE |
| a type slot 79 never scheduled | E_INVALIDARG, as in XCL |

A present uses up its plane's token: the current token is at least the last presented one + 1, so the render
thread's wait for event 2 of the frame two presents back sleeps and the game runs at its interval.

## Frame statistics

Slot 81 is GetFrameStatisticsX: (token, types, UINT* count in/out, entries of 56 bytes). Once a frame 0x1424826a0
asks for the token it presented four frames earlier, with types 0x11100 (render, present, display) and room for 6.
Of a present entry of plane 0 it keeps the queue time (+0x18), of a display entry of plane 0 the flip time (+0x18),
as performance-counter values next to its own frame timings (0x140a1c290, kinds 9 and 10); a failing call or no
entry leaves them out.

`FrameStatistics` keeps the last 16 presents by token:

| Entry | Times (performance counter) |
|---|---|
| present | call: PresentX entered; queue: the copy submitted to the presenting queue; return: PresentX returned |
| display | vsync and flip: IDXGISwapChain::Present returned (no entry when the frame was not shown) |

Render statistics are not measured and not returned. A token not held returns S_OK with no entry.

## PresentX

(plane count, planes, parameters) from the render thread's record (type byte 2; the game breaks on a failing HRESULT,
0x144e9b660). A record holds up to two 0x18-byte entries (resource, dword, width, height), each built into a 0x48-byte
plane:

| Offset | Value | Meaning (*inferred*) |
|---|---|---|
| 0x00 | frame token | the slot-80 token |
| 0x08 | 1 | resource count |
| 0x10 | pointer to the entry's resource | ID3D12Resource* const* |
| 0x18 | RECT {0, 0, width, height} | source rect |
| 0x20 | float[4] {0, 0, 1, 1} (0x146159cd0) | normalized destination rect |
| 0x28 | the entry's dword | ColorSpace; 0 at boot |
| 0x2C to 0x47 | 0 | ScaleFilter, ExtendedDescCount, pExtendedDescs, Flags |

The parameter block (D3D12XBOX_PRESENT_PARAMETERS) is 0x20 bytes, zero except Flags at +0x18 = (record byte +0x3E ==
0); Mesa's Xbox backend sets the immediate flag there. Count 0 (shutdown 0x14248b68a, render-target recreation
0x14248d847) shows nothing. Boot presents one plane: the 3840x2160 slot-127 render target.

## Shim

| Part | Rule |
|---|---|
| Swap chain (`Presenter`) | created at the first present on the presenting queue and the largest visible top-level window of the process: FLIP_DISCARD, 3 buffers, latency waitable object, latency 2, SCALING_STRETCH, Alt+Enter off; the window's client size and the flip-model format of the plane's family (R8G8B8A8, B8G8R8A8, R10G10B10A2, R16G16B16A16). A new size or format resizes after the GPU is idle; a minimized window skips the present |
| Window | the game's own (0x142478440, `sgaWindowClass`, WS_OVERLAPPEDWINDOW at render size). The loader is per-monitor DPI aware (v2); a window larger than its monitor's work area is fitted at the first present (largest centred 16:9 client area, `GameWindowFit`) |
| Recording (`PresentRecorder`) | waits for the latency object, then copies plane 0's source rect into the back buffer when the sizes match, else draws a bilinear full-screen triangle into the largest rectangle of its aspect over black (`PresentScaler`); presents with sync interval 1. Up to 16 allocators, one taken when all earlier ones are still queued; nothing is allocated per frame. A second plane is not composed |
| Colour space | FP16 scRGB, R10G10B10A2 with dword 12 HDR10, else sRGB (SetColorSpace1 where supported) |
| Test pattern | `--present-test`, also for a plane format no flip-model format shares, or MSAA |
| GPU lag (`GpuFrameThrottle`) | each present notes every queue's submitted shim fence, then waits until the GPU finished everything up to the present two before; gives up after 5 s (counted: `presents waited for the GPU`). Without it the game, paced by a timer, retires transient memory by frame count while earlier frames' GPU passes still write argument records into it |

The log gets the first plane and parameters, the swap chain, the first eight presents and the mean interval every 600
presents. A present 250 ms or more after the previous one (first 64) is logged with where the time went: the game and
its slot-80 waits, the latency wait, the back buffer's retire wait, the submission, Present, GC pauses, the fence
mirror's Signal-to-cell time.

## Measured

| What (120 s boots, RTX 4090 unless named) | Result |
|---|---|
| Fence cells at slow presents | equal to the desktop completed value; Signal-to-cell under 30 ms after the first frame |
| Frames in the first 10 to 20 s | 120 to 600 ms: the game's own time while the driver compiles the boot's 53,000 pipelines on every core; then every 33.3 ms |
| Frame-end wait (0x142474740, spins at 0x144fb0ad0) | under 1% of running-thread samples |
| `--profile-threads` | stalls of 15 to 40 s ([loader](loader.md)) |
| Opening cutscene with VirtualQuery in the shims | 1 to 2 fps: one call walks the 2.2 GiB heap's page tables for about 4 ms. QueryVirtualMemoryInformation (about 1 µs) brought the game's 30 fps (7950X3D) |
| One token per interval instead of per origin | the game presented at the display's refresh (4.17 ms at 240 Hz) |

## Options

| Option | Meaning |
|---|---|
| `--frame-rate 30\|60\|uncapped` | the frame events' interval (`FramePacer`): 30 keeps the game's (33333 µs at 60 Hz), 60 one 60 Hz refresh, uncapped a 1 ms grid presented without vsync. The title's own timers read its 30 fps setting (settings +0x210, at +0x1e0fc62, +0x224359a, timer floor +0x2241fdb), so below 33 ms they may step 33 ms (see VIctory-7900XTX's frame-rate patches); physics and animation at 60 fps are not checked |
| `--present-test` | colour bars and a moving block instead of the plane |
| `--output WxH` | another render and present size ([vtables](d3d12x-vtables.md#options)) |
| `--gpu-keep-awake`, `--gpu-keep-awake-turns` | a compute queue of ours runs one 64-thread looped group (about 2 ms, two in flight at most) while the game submitted within 250 ms, keeping clocks up; turns: 20 s on, 20 s off. After VIctory-7900XTX (`VICTORY_CARD_AWAKE`, ported): its replay of a frame took 37.8 ms with the title's gaps and 28.6 ms with the loop (RDNA3). **Warning:** lost the device at 100 to 154 s on an RTX 5090 (issue #64) |

## Unknown

- The values of the plane's ColorSpace and the parameter Flags; how a second plane is placed and blended; the layout
  the console expects the plane in.
- What slot 80's flag 2 and slot 78's period stand for.
