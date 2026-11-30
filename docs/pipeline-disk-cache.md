# Pipeline disk cache and warm-up

The loader keeps every pipeline it builds on disk and can build them ahead of a boot. Read this when a boot compiles
what an earlier one already built, after a translator change, or before changing `PipelineLibraryCache`, the journal or
the warm-up. The console's own pipeline cache file is a different thing ([pipeline-cache.md](pipeline-cache.md)).

```mermaid
flowchart LR
  desc["game description"] --> key["desktop stream<br/>and its key"]
  key --> hit{"key cached?"}
  hit -->|"yes"| load["LoadPipeline<br/>on the calling thread"]
  hit -->|"no, or refused"| build["build thread<br/>(stand-in meanwhile)"]
  build --> store["this process's<br/>library"]
  store -->|"every 5 s or<br/>256 pipelines"| file[("segment file")]
  journal[("journal of<br/>used pipelines")] --> warm["warm-up"]
  warm --> build
```

## Disk cache

The driver's own shader cache stores a compile only once it finishes, so a boot that ends before the largest programs
are built would compile them again. `PipelineLibraryCache` keeps every built pipeline in `ID3D12PipelineLibrary1`
files in `--pipeline-cache <dir>` (default `<work-dir>\pipeline-cache`; `--no-pipeline-cache` turns it off). A cache
hit is synchronous: the game gets the desktop pipeline itself, never a stand-in.

| Item | Rule |
|---|---|
| Key | the first 16 bytes of a SHA-256 over the stream: each subobject's type and payload, the DXIL in place of shader pointers, the input elements. Everything the loader substitutes is in the stream, so in the key. Padding of the blend and depth-stencil descs is zeroed first (`StatePadding`): the game leaves stack bytes there |
| Salt | SHA-256 of a format string and the serialized bindless root signature; files with another salt are deleted, except those of this format under other root-signature options (`--user-data-constants`, `--mesh-launch`, which programs on demand being off also drops): they are kept, unused, with a warning, so a warm-up with other options never deletes what the boots load. The format number (now 2) goes up whenever keys or streams change |
| Refused loads | a key the driver refuses is built anew and not offered again in that process, except one refused with E_OUTOFMEMORY, which is offered again at its next build. The log names each (`is cached but was not loaded`, with the HRESULT and the memory). Mesh streams carry topology `TRIANGLE`: without the subobject every mesh pipeline was refused (`D3D12XPipelineKeyTests`) |
| Opening | every segment is mapped read-only and indexed; a background thread opens them newest first while the device is created. A pipeline whose segment is not open yet is built as if not cached, except one of more than 2 MB of DXIL, whose build thread waits up to 2 minutes for the segments; a segment the driver refuses is deleted |
| New pipelines | every pipeline the loader creates goes there, also one a pipeline host built, refused or ran out of time for: to an empty library of this process, sealed at most 5 s after a store, after every 256 and at exit, written through a `.tmp` file and a rename. A killed boot loses at most those seconds of builds, and builds still running at exit. A store the driver refuses is counted (`built but not stored` in the summary) and the pipeline named |
| Other processes | never write each other's segments; once a minute the folder is listed again and new segments are opened (`Refresh`), so a warm-up beside the game hands its pipelines over within about two minutes ([running.md](running.md#warm-up-in-the-background)) |
| Size | past 32 GiB the oldest segments are deleted when the cache opens |
| Duplicates | a build that finds its key cached when its thread takes it loads the pipeline instead |
| Threads | loads of different keys run side by side; loads of one key wait for each other, since a library's loads of one name must not overlap (two build threads loading the same pipeline faulted in the driver's `LoadPipeline`) |

Segment file `<utc time>-<pid>-<n>.psolib`:

| Field | Content |
|---|---|
| magic, version | `FSPL`, u32 1 |
| salt | 32 bytes |
| counts | u32 name count, u32 0, u64 library size |
| names | 16 bytes each |
| library | the serialized `ID3D12PipelineLibrary`, at a 256-byte boundary |

At device creation the journal's pipelines are looked up in the cache (`JournalCoverage`): one line says how many are
missing, then every 30 s how many of them are built, until none is left. The sample summary counts loads, stores and
refused loads.

## Journal

A boot appends every description whose pipeline a command list first sets (all five slots, derives included) to
`pipelines-used.bin` in the cache folder, once each, in first-use order across boots (`PipelineJournal`).

| Property | Why |
|---|---|
| A record holds each shader as its 24-byte code-block prefix, not its translation | it still names the pipeline after a new translation, which makes every cached pipeline stale |
| Each record is flushed at once; a cut-off record is dropped at the next open | a boot that crashes keeps what it asked for |
| At open, records that name nothing are dropped from the file and a file that is not a journal starts over, with a warning | damage never stops a boot; the pipelines are journalled again at their next use |
| A pipeline the disk cache answered is not seen at use | it enters the journal on the first boot that has to build it |

Slot 86 streams and slot 55 derives are not in the console cache; only the journal brings them to the warm-up. The
idea of keeping the last run's pipelines and starting them early follows VIctory (THIRD_PARTY_NOTICES.md).

**Prebuild** (`JournalPrebuild`, `--prebuild-jobs <n>`, off by default): from device creation on, below-normal
threads build every journal pipeline the disk cache lacks, in first-use order. A prebuild never waits in the compile
budget: one that may not start is tried again in a pass 30 s later, and the prebuild ends after 20 passes that build
nothing. It is off because a run with it passed the machine's commit limit; the warm-up does the same job outside
the game.

## Warm-up

```
fivestar-loader --warm-pipelines <shaders.rpf | cache blob> --shader-dir <fssm> [--translated-dir <dxil>]
    [--program-cache <dir>] [--pipeline-cache <dir>] [--warm-used-only] [--warm-load-cached]
    [--warm-retry-failures] [--warm-jobs N] [--warm-processes N] [--warm-step K] [--warm-match text]
```

It runs no game. It first takes the journal's pipelines in the order the game first asked, then (unless
`--warm-used-only`) every compute and graphics record of the console pipeline cache, and builds each through the
same factory as the game. Programs both the translation and the program cache lack are made on demand first
([programs-on-demand.md](programs-on-demand.md)). `fivestar setup` runs it as the `pipeline-warm` step and
`fivestar run --warm` before a boot.

| Option | Default | Does |
|---|---|---|
| `--warm-used-only` | off | only the journal's pipelines |
| `--warm-load-cached` | off | loads each pipeline the disk cache already holds instead of skipping it, so the driver's own shader cache has its machine code; matters on a cold driver cache |
| `--warm-retry-failures` | off | tries every pipeline an earlier run recorded as refused (Failures, below) |
| `--warm-jobs <n>` | 4 | build threads, split over the processes |
| `--warm-processes <n>` | one per 16 GB of RAM, 1 to 4 | processes (`WarmShards`), each building every n-th pipeline into the same cache: one process admits one compile of more than 2 MB at a time, n processes admit n |
| `--warm-step <k>`, `--warm-match <text>` | all | every k-th record; only records with a program whose name holds the text |

| Rule | Detail |
|---|---|
| Memory | builds go through the boot's compile budget; none starts with less than 8 GB of commit available; `--min-free-memory` and `--max-commit` end the run and its helpers; `--host-pipelines` puts heavy compiles in pipeline hosts |
| 4 MiB of DXIL or more | built alone, in a last pass of the parent, and only with 40 GB of commit available; else left out and logged |
| Order | compute pipelines first, the largest code first |
| Start | waits for the cache's segments to open (seconds), so no cached pipeline answers E_PENDING and is left out |
| Resume | a pipeline whose key is cached is skipped; Ctrl+C finishes the running builds and writes the cache |
| Failures | pipelines the driver refuses are listed in `warm-failures.txt` with the day and a stamp of the loader build, `--host-pipelines`, the driver and the root signature (`WarmFailures`); a later run skips one only while its stamp is the same, for 7 days, and never for E_OUTOFMEMORY, which depends on the machine's state. Lines without a stamp (older builds) are tried again, and stamped lines past the 7 days leave the file at the next run. `--warm-retry-failures` tries all; the summary counts `skipped for a refusal an earlier run recorded` apart from the cached, repeated and held ones, and a held pipeline (`--skip-pipelines`, ray tracing) is no longer recorded. `--d3d12-debug` logs the runtime's reason |
| Log | builds over 20 s are named; counts every 30 s; with several processes a `warm-up shards` line with the time left |

**Warm with the boot's modes.** The warm-up takes the translation and pipeline modes from its own options, and a
mode that changes programs or pipelines (`--mesh-launch`, `--no-typed-image-views`) leaves the cached ones unused.
Pass the boot's options:

```
fivestar-loader --warm-pipelines <shaders.rpf> --warm-used-only --warm-load-cached --shader-dir <fssm>
    --program-cache <dir> --pipeline-cache <dir> --skip-pipelines <the boot's list> --host-pipelines
    --warm-jobs 2 --min-free-memory 6 --max-commit 100 --log warm.log
```

**How long.** On an RTX 4090 with 64 GB, graphics pipelines with a mesh shader take 2 to 6.5 minutes each and
dominate: the full console cache (28,164 pipelines) takes about 9 hours, the pipelines a prologue boot uses about
half an hour. A boot after a full warm-up loads its pipelines without stand-ins.
