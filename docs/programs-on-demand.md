# Programs on demand

The loader translates and compiles a program the first time a pipeline needs it, so a boot needs no up-front
translation of all 25,908 programs. Read this when first uses are slow, when a program fails to compile in a boot, or
before changing `OnDemandPrograms`, `ProgramProducer`, `ProgramWorkers`, `OnDemandStart` or the compile host. Pipelines
themselves are in [d3d12x-pipelines.md](d3d12x-pipelines.md).

```mermaid
flowchart LR
  create["pipeline creation"] --> have{"programs in<br/>--translated-dir or<br/>the program cache?"}
  have -->|"yes"| build["build or load<br/>the pipeline"]
  have -->|"no"| stand["stand-in"]
  stand -->|"journal pipeline: now<br/>else: at first use"| host["compile host:<br/>translate, pick form,<br/>compile"]
  host --> cache[("program cache<br/>name.dxil")]
  cache --> build
```

A program comes from `--translated-dir` when given and there, else from the program cache, else it is made.
`--no-on-demand` turns the making off.

## Making a program

| Step | Rule |
|---|---|
| Translate | `CorpusTranslator.TranslateFile` with the default translator choices |
| Form | the one the adapter runs (native, wave32 variant or mesh superstep form), picked as `variants.json` does; only that form is compiled, and never a mesh fallback |
| Compile | `--shader-backend dxil` (default): the [DXIL backend](dxil-backend.md), each container checked by dxil.dll's validator; what it cannot lower or the validator rejects goes to dxc. `--shader-backend dxc`: dxc for all |
| Rectangle lists | a geometry shader missing from `rect-gs/` is compiled into `<program cache>/rect-gs/` at the first rectangle-list draw |

**Compile host.** The backend runs in a second process, the loader started as `fivestar-loader --compile-host`
(`CompileHost`, server GC): its allocations would pause the game's threads, and a compiler crash must not end the
game. The host translates, picks the form and compiles; it sends back only the source of a form the backend did not
take, which the loader compiles with dxc.

| Host rule | Value |
|---|---|
| Large sources (2,000,000 characters or more) at once | 3 |
| Heap compaction | when idle above 4 GB |
| A request not answered | goes to dxc after 120 s; a host that answered nothing meanwhile is ended |
| A host that ends | is started again at the next request; the requests it held go to dxc |
| No host starts | the backend runs in the loader |

**dxc** (`DxcLibraryCompiler`) is `dxcompiler.dll` loaded into the loader, with `dxil.dll` first so the DXIL is
signed, and dxc.exe's arguments, so the DXIL is the one `fivestar shader translate` writes. It is found from `--dxc`,
`FIVESTAR_DXC`, beside the loader, then the Windows SDK; without it no program is made on demand.

| dxc case | Rule |
|---|---|
| Vertex, mesh and geometry programs | `-Gis`, so two passes computing the same position round it the same (the backend writes no fast-math flags at all) |
| Sources over 2,500,000 characters, or whose -O3 compile took 180 s or more in a `compile-times.tsv` | `-Od` |
| A crash | ends the game: an in-process compile cannot be stopped or isolated |

## Threads and order

| Item | Rule |
|---|---|
| Workers | `--shader-jobs`: half the logical processors with the backend (workers mostly wait for the host), a quarter with dxc; one more thread for sources of 2,000,000 characters or more |
| Memory | work starts only while the machine's reserves and 512 MB per running program are free (`WarmMemoryGuard.RoomForPrograms`) |
| Prefetch | at device creation the programs of the journal's pipelines are queued in first-use order; only half the workers take prefetched work |
| Urgent | the first time a command list sets a stand-in, its programs and its queued creation go before everything prefetched (`StandInPipelines.Promote`) |
| Among urgent | the programs whose stand-ins the frames skip most go first (`ProgramJob.Score`) |

## Pipelines made at first use

Some pipelines must not be stand-ins when the game first draws with them. The game's thread then waits, within a
budget, while the programs are made and the pipeline is built.

| Kind | Which | Wait at first use |
|---|---|---|
| Small compute | shader container of 16 KB or less (the culling chain's argument initialisers: a skipped one leaves its consumers stale counters) | up to 250 ms, within the shared first-use budget (`FirstUseBudget`: 0.25 s per second, at most 1 s) |
| Small graphics | programs of 32 KB or less in all (full-screen clears and blits, the UI shaders) | as small compute |
| Essential | clears, blits and the Scaleform UI programs (`EssentialPipelines`) | up to 10 s, whatever the budgets, the hang watchdog paused |
| Lighting | cascade shadow casters, shadow masks, tiled lighting, `TL_PS`, average luminance, exposure, bloom, tone map (`EssentialPipelines.Lighting`) | up to 60 s, the hang watchdog paused; `--no-lighting-waits` skips them instead |
| One-shot passes | the ped decoration bake and the runtime BC compressors: the game runs them once and keeps the result | as lighting, also with `--no-lighting-waits` |

A game thread never sleeps on programs being made elsewhere and never runs a creation the compile budget has no room
for: the creation goes back to the build threads as urgent and the stand-in stays
([compile budget](d3d12x-pipelines.md#stand-ins), [hang watchdog](debugging.md#hang-watchdog)).

## Program cache

`--program-cache` (default `<work-dir>\program-cache`) holds `<identity>/<adapter>/<name>.dxil`.

| Part | Holds |
|---|---|
| `<identity>` | a hash of FiveStar.Shaders, the translator choices, the compiler, the DXC files and arguments and the runtime headers: a new translator or another `--shader-backend` starts a new folder |
| `<adapter>` | the shader model, wave lane range, mesh tier and measured mesh wave |
| `<name>.fail` | a failure that would repeat (translator refusal, no form for the adapter, a source error); not retried with the same identity |
| `content/<aa>/<key>.dxil` | every compiled program by what it was compiled from (`ProgramContentStore`), shared by all identities and by the compile host |

The content key hashes the HLSL, the profile and optimization level, the compiler, and what the program reads from
the runtime headers (`PreludeClosure`: everything but function bodies, plus the functions its text reaches by name).
So a new translator recompiles only the programs whose HLSL changed, and a prelude change to a function a program
does not reach leaves its key. Their pipelines, keyed by DXIL, stay in the pipeline cache.

## In the log

| Line | Says |
|---|---|
| `programs on demand: N asked for, M translated, of which R restored from the content store, C compiled, ...` | counts, the average and longest time to ready, failures by cause, queued, running, waiting for memory |
| `DXIL backend N, dxc M (U not lowered, I rejected by validation)` | which compiler made the programs |
| `compile host: N started, E ended, G GB private` | the host's life |
| the stand-in summary | small compute, clears and blits, and lighting pipelines made at first use and those not within their wait; the most skipped pipelines with how each comes |
| `--log-skips <name,...>` | each first use while unbuilt and each skipped draw or dispatch of the named stand-ins |
