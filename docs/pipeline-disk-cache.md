# Pipeline disk cache and warm-up

The loader keeps every pipeline it builds on disk and can build them ahead of a boot. Read this when a boot compiles
what an earlier one already built, after a translator change, or before changing `PipelineLibraryCache`, the journal or
the warm-up. The console's own pipeline cache file is a different thing ([pipeline-cache.md](pipeline-cache.md)).

## Disk cache

The driver's own shader cache stores a compile only once it finishes, so a boot that ends before the largest
programs are built compiles them again next time. `PipelineLibraryCache` keeps every built desktop pipeline in
`ID3D12PipelineLibrary1` files in `--pipeline-cache <dir>` (default `<work-dir>\pipeline-cache`; `--no-pipeline-cache`
turns it off).

```mermaid
flowchart LR
  desc["game description"] --> stream["desktop stream + key"]
  stream --> hit{"key in the cache?"}
  hit -->|"yes"| load["LoadPipeline on the calling thread"]
  hit -->|"no, or the driver refuses the load"| build["build thread (stand-in after 1 s)"]
  build --> store["StorePipeline into this process's library"]
  store --> file["written every 5 s or 256 pipelines, at the end of a timed-out run and at exit"]
```

| Item | Rule |
|---|---|
| Key (pipeline name) | the first 16 bytes of a SHA-256 over the stream: each subobject's type and payload, the DXIL itself in place of shader pointers, the input element count and the elements' semantic names and fields; the root signature is left out (the salt covers it). Everything the loader substitutes (renamed input elements, render-target and depth format substitutes, the program variant's DXIL) is in the stream, so in the key. The padding of the blend and depth-stencil descs is zeroed first (`StatePadding`): the game leaves stack bytes there, which gave one pipeline a new key on every boot |
| Salt | SHA-256 of a format string and the serialized bindless root signature; files with another salt are deleted. The format string's number goes up whenever keys or streams change (now 2) |
| Refusals | `LoadPipeline` compares the stream with the one the pipeline was stored with. A key the driver refuses is built anew and not offered to the driver again in that process. Mesh pipelines were all refused (debug-layer warning 972) until their stream named the topology type: the runtime keeps the mesh shader's output topology as the pipeline's, and a stream without the subobject reads as undefined. Translated mesh programs output triangles, so mesh streams carry `TRIANGLE` (checked on WARP by `D3D12XPipelineKeyTests`) |
| Segment file `<utc time>-<pid>-<n>.psolib` | `FSPL`, u32 version 1, the 32-byte salt, u32 name count, u32 0, u64 library size, the 16-byte names, then the serialized library at a 256-byte boundary |
| Opening | every segment is mapped read-only and its names indexed; a background thread gives the segments, newest first, to `CreatePipelineLibrary` (8 segments, 830 MB: 0.9 s) while the device is created. A pipeline whose segment is not open yet is built as if not cached. A segment the driver refuses (D3D12_ERROR_ADAPTER_NOT_FOUND, D3D12_ERROR_DRIVER_VERSION_MISMATCH, a damaged blob) is deleted |
| New pipelines | go to an empty library of this process. At most 5 s after a pipeline is stored, after every 256 new ones and at exit it is sealed (a new empty library takes new ones at once), written to a segment file of its own through a `.tmp` file and a rename, and replaced by that file mapped read-only; no lock the game waits on is held while the driver serializes. A boot that is killed or crashes loses at most those few seconds of builds; once a minute it lost up to a minute's, thousands at a boot's start, and the next boot sat on a black screen building them again. Idle stretches write nothing, so segments come in bursts while the game builds |
| Journaled pipelines not cached | at device creation the journal's pipelines whose programs are made are looked up in the cache (`JournalCoverage`); when some are missing one line says how many (the game builds them at first use, and the screen may stay black meanwhile), then every 30 s how many of them are built and cached, until none is left or nothing changes for 5 minutes. Those whose programs are not made yet are looked up at each line |
| Size | past 32 GiB the oldest segments are deleted when the cache opens |
| Other processes' segments | once a minute the folder is listed again and segments other processes wrote since are mapped and opened (`PipelineLibraryCache.Refresh`): a warm-up run beside the game hands its pipelines to the game within about two minutes, and the warm-up skips what the game built. A segment the process cannot use is passed over, not deleted |

A build that finds its key in the cache when its thread takes it loads the pipeline instead: the game asks for the
same desktop pipeline again (game pipelines that differ only in what the desktop form drops, such as the root
signature) while the first build still waits in the queue.

Processes never write each other's segments, so the game and the warm-up can share the folder, also at the same time
([running.md](running.md#warm-up-in-the-background)). A cache hit is
synchronous: the game gets the desktop pipeline itself, never a stand-in. The sample summary counts loads, stores and
loads the driver refused.

## Warm-up

`fivestar-loader --warm-pipelines <shaders.rpf | cache blob> --shader-dir <fssm> [--translated-dir <dxil>]
[--program-cache <dir>] [--pipeline-cache <dir>] [--warm-jobs N] [--warm-step K] [--warm-match text] [--warm-used-only]`
runs no game. Programs come from the translation and the program cache, and those both lack are made on demand
first, as in the game ([Programs on demand](programs-on-demand.md)), so the game's next boot finds programs and
pipelines ready. On the
default adapter it first takes the pipelines earlier boots asked for (the journal, below) in the order the game first
asked, then (unless `--warm-used-only`) reads the console pipeline cache ([pipeline-cache.md](pipeline-cache.md)) and
turns every compute and graphics record into the description slots 67 and 57 would get, and builds each through the same factory as the game, on
`--warm-jobs` threads (default 4), without a time limit. No build starts while less than 8 GB of commit is available; a pipeline with 4 MiB of DXIL or more is built alone on its own thread and only with 40 GB of commit available, else it is left out (logged) for a later run or the game: one ray-traced shadow program passed 30 GB in the NVIDIA driver. Compute pipelines go first, the
largest code first. A pipeline whose key is cached is skipped, so a stopped run (Ctrl+C finishes the running builds
and writes the cache) resumes; pipelines the driver refuses are listed in `warm-failures.txt` in the cache folder
and not retried while their key stays the same. Builds over 20 s are named in the log; every 30 s it prints the
counts. `--warm-step K` takes every K-th record, `--warm-match` only records with a program whose name contains the
text. With `--d3d12-debug` the runtime's reason for each refused pipeline goes to the log. Its builds go through the same compile budget as a boot's, `--min-free-memory` and `--max-commit` end it (and its helper processes) as they end a boot, and with `--host-pipelines` its heavy compiles run in pipeline hosts, so a quiet-slot pre-build after a merge stays within memory: `fivestar-loader --warm-pipelines <shaders.rpf> --warm-used-only --shader-dir <fssm> --program-cache <dir> --pipeline-cache <dir> --warm-jobs 2 --host-pipelines --min-free-memory 6 --max-commit 100 --log warm.log`. `fivestar setup` runs it as the `pipeline-warm` step ([setup.md](setup.md)).

**Processes.** `--warm-processes <n>` (default one per 16 GB of RAM, 1 to 4: 3 on a 64 GB machine) splits the warm-up
over that many processes of the loader (`WarmShards`, `--warm-shard i/n`), each building every n-th pipeline into the
same cache with its share of the threads and of `--max-driver-compiles`; their lines reach the log prefixed with their
shard, and every 30 s a `warm-up shards` line gives the run's progress and the time left. One process admits one compile
of more than 2 MB at a time, so the 4-thread warm-up of a 4,195-pipeline journal held at 0.8 pipelines a second (2,651
refusals of that rule in 28 minutes, while its compiles grew private bytes by only 1.5 GB); n processes admit n. Pipelines
of 4 MiB of DXIL or more are left to a last pass in the parent, one at a time, after the shards end. A shard ended by a
memory limit or Ctrl+C leaves its pipelines to that pass or to a new run, which skips what the cache holds.

**Modes.** The warm-up takes the boot's translation and pipeline modes from its own options, and a mode change
leaves the cached pipelines unused: `--mesh-launch` gives mesh programs a payload (a new program-cache folder) and its
pipelines an amplification stage (a new DXIL key). Boot w115 ran `--mesh-launch` on a cache warmed without it: 3,121
programs were made on demand (none in w113 without it, on the same cache), ready after 58 s on average, and it skipped
3.3 million draws and dispatches against w113's 1.4 million. Warm with the boot's exact modes before the
first boot of a new mode:
`fivestar-loader --warm-pipelines <shaders.rpf> --warm-used-only --shader-dir <fssm> --program-cache <dir> --pipeline-cache <dir> --mesh-launch --skip-pipelines <the boot's list> --warm-jobs 2 --min-free-memory 6 --max-commit 100 --log warm.log`
(with `fivestar run --warm`, put the same options after `--`).

**The driver's own cache.** The driver keeps the machine code it compiles in a shader cache of its own, which appears
to be shared by every executable and keyed on the shaders: a pipeline loaded from the disk cache is compiled again when
that cache lacks it. `--warm-load-cached` loads each pipeline the disk cache holds instead of skipping it, which warms
that cache: its shards loaded 7 to 14 a second each, the same pipelines loaded again went at 190 a second, and 286
pipelines warmed that way loaded in under a second each time from builds that had never run (a new executable, the
same one with a new timestamp, two commits). Boots after a warm-up with it (w497, w498) had no pipeline built a
minute late; w407, without it, had 929. The gain is on a cold driver cache: an RTX 5090 tester (#64) emptied it before
each of three 8-minute boots and the warmed one had 15% lower median frame time; on an already warm driver cache the
flag changes nothing measurable. The driver keeps little (about 35 MiB after a boot), and the warm-up builds a few
pipelines of the used set that a given run never asks for.

Slot 86 streams and slot 55 derives are not in the console cache; the journal brings them to the warm-up.

**Journal.** A boot appends every description whose pipeline a command list first sets (all five slots, derives
included) to `pipelines-used.bin` in the cache folder, once
each, in first-use order across boots (`PipelineJournal`). A pipeline the disk cache answered is not seen at use, so it
enters the journal on the first boot that has to build it (after a new translation). The idea of keeping the last
run's pipelines and starting them during loading follows VIctory (THIRD_PARTY_NOTICES.md). A record
holds the description with each shader as its 24-byte code-block prefix, not its translation, so it still names the
pipeline after a new translation, which makes every cached pipeline stale (the DXIL is in the key). A vertex shader
given as a container then takes its input signature from the extracted program of that prefix, the same ISG1. Each
record is flushed at once, so a boot that crashes keeps what it asked for; a record cut off is dropped when the next
boot opens the file. `--warm-step` and `--warm-match` apply to the journal's pipelines too.

**Prebuild.** From device creation on, a boot builds every journal pipeline the disk cache lacks, in first-use
order (`JournalPrebuild`, `--prebuild-jobs <n>` threads of below-normal priority; off by default until a boot A/B shows it helps without adding device removals: w64d ended at a commit charge of 82 of 79.4 GB with 12 compiles in flight, and testers have 16 GB machines): before, a
journal pipeline was queued only when the game created it, just before its first use, so the world's G-buffer
pipelines each cost a 20 to 60 s driver compile at the cutscene (w64e took over 10 minutes to reach the world). A
prebuild never waits in the compile budget: one that may not start now is given back and tried again in a pass 30 s
later, as is one whose programs or linked producer the boot's prefetch has not made yet; the prebuild ends after 20
passes in a row that build nothing. The sample line counts what it built, found cached, gave back and refused. The
idea follows VIctory, which starts the last run's pipelines at device creation (THIRD_PARTY_NOTICES.md).

**Measured (RTX 4090, 64 GB, 4 jobs, driver cache partly warm).** Every 20th record (1,409 pipelines): 1,367 handled
in 26 minutes, 981 built into 137 MB (about 140 KiB each), the rest refused by the runtime (E_INVALIDARG, the stage
linkage errors under Unknown). Graphics pipelines with a mesh shader take 2 to 6.5 minutes each and dominate, so the
full 28,164 take about 9 hours. Alone, the screen-probe compute programs take 73 to 109 s; the ray-traced shadow
programs in the dispatch-loop form took over 500 s and more than 30 GB in the driver. A 180 s boot after an empty
cache stores about 56,000 pipelines (the other 15,000 are still queued when it ends); the next boot loads them
without stand-ins: no stand-in in its first 10 s (against 5,000 cold), 108 presents by then (115 cold).
