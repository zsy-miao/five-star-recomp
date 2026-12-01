# Roadmap

Goal: the 3D world on screen and looking right, then 30 fps, then 60. Current results: [Status](Status.md).

## Now

| Step | State | Next |
|---|---|---|
| Boot to the world | done; startup freeze fixed | longer boots past the prologue card |
| Device loss | gone in a 14-minute boot on NVIDIA | new areas add shaders to the driver's table; the RTX 5090 report (#64) |
| Surface colour | right for most surfaces; characters draw again | clothing, vehicles, hair |
| Lighting | sun, cascade shadows, sky and a stand-in ambient term | ray-traced shadows and ambient |
| Frame rate | about 180 ms a frame at the first prompt (5.5 fps, RTX 4090) | game memory in video memory; faster shaders |

## Frame rate

| Item | State |
|---|---|
| Game memory in video memory | measured: GPU reads are 25 to 280 times faster there; the write-combined graphics heap is there by default (about 100 ms less a frame at the first prompt on an RTX 4090; `--no-bar-graphics-memory` to compare); the character skinning's output buffers are measured next |
| Shared game heap | blocked by the 64 KiB address map; needs a finer map (translator batch) |
| Translator batch | fast stores, no wave emulation where unneeded, #61, #62: tested, ~7% faster |
| Shader replay | capture one dispatch in a boot, replay and time it offline (`fivestar shader replay`) |
| Hand-written shaders | `--shader-overrides`; first targets from the replay ranking |
| Lower resolution | `--output 1920x1080` works (renders 1280x720) |

## Later

| Item | State |
|---|---|
| Ray tracing | passes skipped, stand-ins fill their outputs; real BVH builds open |
| Hair holes | tile classify leaves empty tiles |
| Audio sync | drifts while frames are slow; follows frame rate |
| AMD GPUs | world geometry draws since #55; not tuned |
| Proton / Steam Deck | not started |

Details per area: [loader.md](https://github.com/ThatRecompDev/five-star-recomp/blob/main/docs/loader.md),
[shader-translation.md](https://github.com/ThatRecompDev/five-star-recomp/blob/main/docs/shader-translation.md),
[gpu-resources.md](https://github.com/ThatRecompDev/five-star-recomp/blob/main/docs/gpu-resources.md).
