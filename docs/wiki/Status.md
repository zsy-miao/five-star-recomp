# Status

GTA VI does not run yet. Updated 29 November 2026.

## Where it is

- **Boots to the world.** Logo, intro, first-run screens, story load and the opening scenes run; the start-up freeze
  is fixed.
- **Picture, by stage** (read from one frame's intermediate images, `--dump-frame`):
  - Geometry, normals, depth: right.
  - Surface colour: right for most surfaces since textures the game still uses are no longer retired by their
    neighbours. Characters and clothing draw when the skinned passes are not skipped. Open: hair, vehicle bodies,
    some odd colours.
  - Lighting: sun with cascade shadows, sky, and a stand-in ambient term reach the frame; the prologue cell and
    yard read as the game's sunset scene, the figure lit and textured. Fixed on 28 November: the blocky 16-px bands
    of sun and shadow (a tile-list program counted lanes per 32-lane half on NVIDIA, so about half the tiles were
    never lit), and many pixel shaders reading the wrong interpolant (the console numbers only the inputs a shader
    reads). Open: no ray-traced distant shadows or leak plugging, some ped shadow casters skipped at first use.
  - Hair: no longer explodes. At every present we released the game's cross-queue memory waits, about 85% of them
    before their writer had run, so hair and exposure passes read half-written memory (the red wash). A wait whose
    writer is already submitted now holds; this also made frames faster (median 497 to 359 ms in the cell scene).
    Open: detached clumps.
  - Post-processing: the posterized rings and most of the smear are gone since a translator fix for literal
    samplers. The orange 16-px motion-blur tiles are gone: the velocity target held 240,000-345,000 infinite
    texels a frame (of 921,600). The memory-wait fix took that to about 70,000; the rest came from vertex and mesh
    programs writing their outputs to the wrong registers (a register packed into another output's halves, or a
    clip distance also exported as an output, shifted the later ones), so a G-buffer pass divided by a previous
    position whose w was 0. With the program's own output table: none (w762).
- **Flickering objects: fixed (29 November).** Buildings, furniture, the ground and the player's body came and went
  from frame to frame: only 2 of 40 consecutive frames were whole. Our indirect-argument clamp charged a work budget
  with a compare-exchange that gave up after 64 tries, so where many records charged at once about 1,000 mesh records
  a frame ran empty, a different set each frame. The charge now retries until it holds: 40 of 40 frames stable
  (w982). Found with `--snapshot-self-check`, which compares our copies of title data with title memory.
- **Device loss (NVIDIA):** fixed in one 14-minute boot. The driver gave the device up inside `ExecuteCommandLists`
  when an internal shader table passed its 512 MiB maximum (no timeout, no GPU fault). A third of the table was the
  driver's background recompiles; the loader now turns those off (`--driver-background-work` turns them on), and
  the table stays at about 350 MiB. Open: the mode may need Windows developer mode; new areas add shaders; an
  RTX 5090 report (#64) loses the device earlier in another way.
- **Speed:** a world frame takes about 170-260 ms (260 with character bodies drawn). The GPU waits at barriers more than
  it computes: replayed alone the heaviest passes take microseconds. Batching the indirect-argument clamps saved
  about 25% of GPU time per frame in a matched scene and is on by default (`--no-indirect-batch` turns it off).
  Game memory in video memory gains little (measured). Textures are now converted once by default (28 November):
  a texture is converted when made and again only when its memory is written, instead of being re-read at every
  use, which cut the texture bytes read on the way to the first world prompt from 132 to 74 GB with the same picture
  (`--no-texture-convert-once` turns it off).
- **Frozen PROLOGUE card: fixed (27 November).** A translator bug made one cascade-shadow compute program write its
  lists over the start of a graphics heap, which holds the quad the final composite draws. With the fix the game
  shows the prologue yard as live 3D past the card, still wrongly lit.
- **Translation output changed again (28 November, twice):** prologue registers, pixel-shader inputs, packed f16
  and 64-bit constants, denormal min/max, lane-counting programs pinned to 64 lanes, and 333 whole-wave mesh
  programs now native (any-lane exchange, capped at 48). Shaders are translated and compiled again on the next run
  (hours on a first run; `--warm-load-cached` helps on a cold driver cache). The build also no longer embeds the checkout path, so one shader cache serves
  every checkout; before, a new checkout started cold, stalled at first-use compiles and tripped the game's own 30 s
  hang watchdog.
- **`--clamp-enhanced-barriers` fixed (28 November):** on compute lists it named a vertex scope the runtime refuses,
  so those lists failed Close and their work was lost (and the NVIDIA driver could crash after it). Now on by
  default: on an RTX 5090 it gave 12.5% more frames with the same picture (`--no-clamp-enhanced-barriers` turns it
  off). The first run after a translator change rebuilds a few hundred pipelines, so it is slower once.
- **AMD:** world geometry draws since #55.

## Known problems

| Problem | Next step |
|---|---|
| Lighting pass shades almost no pixels | find why its depth-equal test fails; then directional light and ambient inputs |
| Driver shader table has about 160 MiB of headroom | smaller translated shaders |
| Character depth pass (LinearDepthSkin) too slow to run | held; 333 of its mesh programs now run native, the rest need fewer exchanges |
| GPU writes to game memory in system RAM are slow | video-memory homes by allocation attributes (`--bar-graphics-memory`, parked: device hang) |
| Magenta lines in the yard | the game's own fill of a decoration atlas that never receives real tiles; not traced further yet |
| Ray tracing | not built; those passes are held and stand-ins fill some outputs |
![Progress](progress.svg)

## Components

| Area | Result |
|---|---|
| Shaders | all 25,908 native programs translate and compile to DXIL; our own DXIL backend, dxc as fallback |
| Shader cache | a re-run with nothing changed takes 26 s instead of about 70 minutes |
| Driver pipelines | about 3,850 pipelines warm up in about 35 minutes; ray-tracing ones are skipped |
| Mesh fallback | all 8,765 mesh programs also build as compute plus vertex pulling, for GPUs without mesh shaders |
| Translator checks | 520 shader tests, most on D3D12 WARP; the RDNA decoder matches LLVM on all 44 million instructions |
| Archives | about 68% of archive bytes extract; file names unknown |
| Textures | all 357,115 export exactly with the user's BCPack tables (99.44% without) |
| Models | 99.94% of 4.3 million geometries decode; OBJ export |
| Videos | 515 Bink 2 videos extract |
| Audio | all 1,603,231 sounds export (Opus, XMA2, PCM); XMA2 decoder matches FFmpeg |
| Executable | all 587 imports resolved; the six Xbox libraries load |
| Console runtime | 161 GDK functions shimmed; saves, user and store work offline |
| Graphics (D3D12.X) | every console object wraps a desktop one; console-only methods are logged |
| Setup | `fivestar setup` prepares a dump in one resumable command |

Details per area: [Roadmap](Roadmap.md).
