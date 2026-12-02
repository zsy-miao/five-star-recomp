# Status

The game starts and reaches its first moment of control; it is not playable yet (about eight frames a second on an RTX 4090). Updated 2 December 2026.

## Where it is

| Area | State | Open |
|---|---|---|
| Boot | logo, intro, first-run screens, story load and the opening scenes run; at the first prompt the character answers the left stick and the camera follows (gamepad, or keyboard and mouse: [input](https://github.com/ThatRecompDev/five-star-recomp/blob/main/docs/input.md)) | longer boots past the opening |
| Geometry, normals, depth | right | |
| Surface colour | right for most surfaces; characters and clothing draw when the skinned passes run; every mesh and pixel pair links (17 pairs over the desktop output limits used to stay skipped); the print on a character's shirt is steady (some draws read a stale sampler table); textures the GPU copied into follow their memory again once its pages are remapped (black walls and shop fronts fixed) | vehicle bodies, some odd colours |
| Lighting | sun with cascade shadows, sky and a stand-in ambient term reach the frame | ray-traced distant shadows, some ped shadow casters skipped at first use |
| Hair | drawn; passes no longer read half-written memory since memory waits hold until their write lands | strands flung for a frame in some runs (a program running past its step cap; being traced) |
| Post-processing | posterized rings, smear and the orange motion-blur tiles are gone | |
| Frame stability | consecutive frames at the first prompt pass the gate (`fivestar stability`: invariant rows, frame-to-frame and one-frame checks); the one-frame bright sliver is gone (draws read their indirect records after the pass that writes them), and so are the pale blocks on glass (with ray tracing off, two passes gave untraced reflection rays the sky's light; they are held now); textures whose memory is mapped late fill in once it is (same fix as the walls) | |
| Device loss (NVIDIA) | gone in a 14-minute boot since the driver's background recompiles are off (`--driver-background-work` turns them on) | may need Windows developer mode; an RTX 5090 report (#64) loses the device another way |
| Speed | a frame at the first prompt takes about 123 ms on an RTX 4090 and the GPU is busy for nearly all of it (cascade shadows, the G-buffer passes and mesh draws in the emulated wave form are the largest parts); since 1 December the game's graphics heap, its GPU-written range and the GPU pool's read-write pieces live in video memory by default (about 181 ms without the last two, 273 ms with none) | 64-lane mesh programs on 32-lane cards: a paired form (one thread runs two console lanes, `--paired-lanes`) takes the GPU queue from about 112 to 65 ms, but still flickers for single frames, so it is off by default; see [Roadmap](Roadmap.md) |
| AMD | world geometry draws since #55 | not tuned |

A translator change makes the next run translate and compile the shaders it uses again; `fivestar run --warm` does it
before the boot.

## Known problems

| Problem | Next step |
|---|---|
| Driver shader table has about 160 MiB of headroom | smaller translated shaders |
| Character depth pass (LinearDepthSkin) too slow to run | held; 333 of its mesh programs run native, the rest need fewer exchanges |
| GPU reads of game memory in system RAM are slow | video-memory homes by allocation attributes: the graphics heap, the GPU-written range and the GPU pool's read-write pieces are there by default (`--no-bar-graphics-memory`, `--no-plain-video-pages`, `--no-bar-pool-pieces` to compare); one pool piece our own code reads on the CPU is next |
| Teal patches seen once on people through a lit window in the opening cutscene | seen in 1 of 6 runs with the new video-memory homes, never reproduced; every counted path for stale data was zero. If it shows again, `--no-plain-video-pages` and `--no-bar-pool-pieces` split it |
| Ray tracing | off by default: those passes are held and stand-ins fill some outputs; with `--raytracing` the game's ray programs run, and work is on giving them structures they can read (#34) |

![Progress](progress.svg)

## Components

| Area | Result |
|---|---|
| Shaders | all 25,908 native programs translate and compile to DXIL; our own DXIL backend, dxc as fallback |
| Shader cache | a re-run with nothing changed takes 26 s instead of about 70 minutes |
| Driver pipelines | about 3,850 pipelines warm up in about 35 minutes; ray-tracing ones are skipped |
| Mesh fallback | all 8,765 mesh programs also build as compute plus vertex pulling, for GPUs without mesh shaders |
| Translator checks | 656 shader tests, most on D3D12 WARP; the RDNA decoder matches LLVM on all 44 million instructions |
| Archives | about 68% of archive bytes extract; file names unknown |
| Textures | all 357,115 export exactly with the user's BCPack tables (99.44% without) |
| Models | 99.94% of 4.3 million geometries decode; OBJ export |
| Videos | 515 Bink 2 videos extract |
| Audio | all 1,603,231 sounds export (Opus, XMA2, PCM); XMA2 decoder matches FFmpeg |
| Executable | all 587 imports resolved; the six Xbox libraries load |
| Console runtime | 161 GDK functions shimmed; saves, user and store work offline |
| Graphics (D3D12.X) | every console object wraps a desktop one; pipelines, descriptors, barriers and the console-only methods the game calls are translated |
| Setup | `fivestar setup` prepares a dump in one resumable command |

Details per area: [Roadmap](Roadmap.md).
