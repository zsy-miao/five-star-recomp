# Ray-tracing stand-ins

The loader builds no acceleration structure yet, so the game's ray-tracing passes are held and the lighting gets
stand-in values where it would read their results. Read this page when a lighting or shadow fault might come from a
held pass, or before changing which passes are held. The instruction itself is in
[ray-intersection.md](ray-intersection.md), the game's structures in [raytracing.md](raytracing.md). Code:
`Pipelines/RayTracingPrograms`, `Binding/RtStandIns`, `Binding/ShadowMaskTiles`.

```mermaid
flowchart LR
  pipe["pipeline set"] --> traces{"traces rays or<br/>only serves them?"}
  traces -->|"no"| run["built and run"]
  traces -->|"yes"| held["held: a stand-in,<br/>work skipped"]
  held --> fill["stand-in fill<br/>of its texture outputs"]
  fill --> light["lighting reads<br/>the filled outputs"]
  run --> light
```

## Which pipelines are held

Without `--raytracing` a pipeline is held (never built or loaded from the pipeline cache, its draws and dispatches
skipped and logged once) when one of its programs:

| Kind | How it is known | Programs |
|---|---|---|
| traces rays | its HLSL includes `rdna_bvh.hlsli`; later boots and the compile host read a marker beside its DXIL (`<name>.rt`, `<name>.rt0` for one that does not); without a marker its console code is searched for an `image_bvh` instruction | 64 of the 25,908 |
| only serves ray tracing (`RayTracingPrograms.ServesRays`) | by name | the `bvh_` groups (skinning for structures never built), `CS_RaytracingResolve`, `rtdirectionalshadows`, the reflections' `sr_tracing~CS_DeferredFallbacksAlpha_SkyProbe` ([below](#reflection-rays)) |

Programs of `--translated-dir` have no marker and are not held. A program named for ray tracing that traces none is
built and run, so `--skip-pipelines Raytrac` is not needed; it would hold these passes, none of which has a stand-in:

| Pass | What it does |
|---|---|
| `deferred_tiled~CS_LaserLightShadowRaytracingFallback` | stores "no hit" per element of the buffer the held trace would fill |
| `shadowmask~CS_GenerateShadowMasks_Raytraced`, `_RaytracedCheckerboard` | sample the cascades and write the shadow masks |
| `CS_PPR_RaytraceFallback`, `CS_ScreenProbes_TraceRays_Fallback`, `CS_Primary_Gather_Fallback`, `CS_GatherAndShadeAlpha_Fallback`, the `_Voxels` forms | trace nothing |

With `--raytracing --rt-traversal` the traversal programs run; every program made on demand defines
`FIVESTAR_BVH_MISS` otherwise (`BvhMiss`, part of the program cache identity): every node misses, nothing is read
and the game's traversal loops end at once. Without it such programs walked whatever memory the T# base pointed at
until the driver reset the device.

## What stands in

`RtStandIns` is on without `--raytracing`; `--no-rt-stand-ins` turns it off. The outputs are approximations: the
first fill of each rule is a warning naming the pipeline, and every sample line counts the UAVs each rule filled.

| Held pass | Written instead | When |
|---|---|---|
| ray-traced shadow passes (`shadowmask~CS_TraceShadowRays_*`, `rtdirectionalshadows~*`) | fully lit | at the skipped dispatch |
| planar reflections (`CS_PPR_Raytrace`) | black | at the skipped dispatch |
| screen-probe light (its rays are held) | a share of the scene's own light, or a constant grey | after `CS_ScreenProbes_TemporalResolve` runs |
| lamps' shadow-mask tiles (`ShadowMaskTiles`) | tiles still unset become lit | after a packed denoiser's indirect dispatch, while a trace was skipped in the last 2 s |

### Reflection rays

The reflections (`sr_tracing`, `sr_denoising`) give every pixel of a reflecting surface a ray at half resolution. The
ray budget hands some to a fallback (ray state 1) and bins the others for the trace (state 2), which is held:

| Pass | With the trace held | Now |
|---|---|---|
| `CS_DeferredFallbacksAlpha_SkyProbe` | the glass layer's fallback rays take the sky probe's light | held, writes nothing |
| `CS_RayMiss_<hash>` | every binned ray counts as missed and takes the sky probe's light | runs |
| `CS_ResolveScreenSpace` | writes the rays the screen march resolved | runs |
| `CS_RayMiss_Volumetrics`, `CS_DeferredFallbacksWater_SkyProbe` | sky light for volumetric and water rays | run |

The sky is hundreds of times brighter than a dark room, so in an opening interior the window glass was covered with
bright pale-blue 8x8 tiles and striped half tiles, other ones every frame (the rays' texels, spread by the denoising
and upscale passes). With `CS_DeferredFallbacksAlpha_SkyProbe` held the blocks are gone, whether `CS_RayMiss` runs or
not; holding `CS_RayMiss` alone left them. So only the fallback is held: the glass layer gets no light from its
fallback rays, and every binned ray still takes the sky's light as a missed one, indoors too (no fault from that
shows in that interior or in the room of the first prompt). Nothing is written in the held pass's place; what these rays
should get is the trace's work.

**Which records.** A held pass's fill takes only the table records its programs store textures through
(`StoredRecords`: the record of each T# an `image_store*` or `image_atomic*` takes). The whole reach holds other
passes' textures: filling it set the cascade shadow textures fully lit (`--rt-stand-ins-reach` still does that). Only
float colour views and R32_UINT views the game also reads as R9G9B9E5 are written; no other integer view is.

| Held pass | Reach (records of s4, s5) | Stored through |
|---|---|---|
| `CS_RTDistantShadowTrace32_Tiled`, `..LeakPlug32_Tiled`, both `TemporalUpsample4X` forms | 71, 15 | s5:10 |
| `CS_RTDistantShadowCopyDepthHalfRes` | 71, 3 | s5:2 |
| `CS_RTDistantShadowFinalUpsample` | 40, 5 | s5:3 |
| `shadowmask~CS_TraceShadowRays_Checkerboard` | 179, 15 | s5:10 to 12 |
| `CS_PPR_Raytrace` | 107, 12 | s5:7 to 9 |

**Screen-probe light** (`AmbientLight`, `--rt-ambient`). The default, `scene[:share[:tint]]`, takes the mean of a
32x18 grid of the game's cached screen radiance (the output of `tiled_lighting~CS_CacheScreenSpaceRadiance`),
measured on the GPU after that pass and written a frame later as a grey of its luminance (tint 0) or with its colour
(tint 1). `constant[:level]` writes a grey (0.6), which is also what is written until the first measurement. The
value goes to the resolve's light views only; an R32_UINT light view is written R9G9B9E5-packed and copied into its
shadow on the same list (`SharedExponentAliases`). The idea of taking the level from the cached radiance is from
VIctory's 7900 XTX fork; none of its code is used.

**Lamp shadow masks.** The lighting looks a shadowed light up per 8x8 tile in a table (R32_UINT, one screen of tiles
per light slot):

| Tile value | Meaning |
|---|---|
| up to 0xf (packed masks) or 0xff | the tile's visibility |
| 0x100 + n | the tile's place in the mask atlas (2048x1824 R8_UINT) |
| 0xffffffff | the clear value; read as a place far outside the atlas: shadowed |

With the traces held next to no tile gets a place, so every lamp with a ray-traced shadow would be dark. Tiles still
at the clear value are set to lit on the flags' scale (the flags are dword 0x88 of the constant buffer at byte 0x1640
of the shared table). Without `--shader-dir` or with the flags unreadable nothing is replaced.

## Options

| Option | Default | Does |
|---|---|---|
| `--no-rt-stand-ins` | on | held passes leave their outputs as they are |
| `--rt-stand-ins-reach` | off | a fill writes every texture UAV in its programs' reach, not only the records they store through |
| `--rt-ambient scene[:share[:tint]]` | share 1, tint 0 | the screen-probe light's stand-in follows the scene's cached light |
| `--rt-ambient constant[:level]` | level 0.6 | a constant grey instead |
| `--raytracing`, `--rt-traversal` | off | the builder's CPU paths; run the traversal programs ([raytracing.md](raytracing.md)) |

## Unknown

- Whether the sun's tile-edged dark bands some runs showed on lit ground are all explained by the tile lists that a
  wave64 classification program lost on 32-lane waves (now pinned to 64 lanes).
