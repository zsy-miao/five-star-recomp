# Loader

`fivestar-loader` (`src/FiveStar.Loader`) maps the console's x64 PE images into its own process on desktop Windows
and binds their imports to C# shims, to other images it mapped, or to System32. The Xbox code is ordinary x86-64, so
nothing is translated. Read this page to add a shim, to see why an import does not resolve, or to find a loader
option; [architecture.md](architecture.md) shows where the loader sits.

## Loading an image

```mermaid
flowchart TD
  map["Map<br/>VirtualAlloc at the preferred ImageBase, else anywhere<br/>(an image without .reloc then fails); headers and sections copied"]
  reloc["Relocate<br/>.reloc entries DIR64, HIGHLOW, HIGH and LOW, when the base moved"]
  exports["Exports<br/>read before the imports are bound, so import cycles resolve"]
  imports["Imports<br/>normal and delay-load imports (delay imports bound at load),<br/>by name and by ordinal; order in Import resolution"]
  patch["Patch<br/>the code patches for this module, while the pages are still writable"]
  protect["Protect<br/>PAGE_* per section from its characteristics; headers read-only"]
  pdata[".pdata<br/>RtlAddFunctionTable, so SEH, C++ EH and stack walks work through the image"]
  tls["TLS<br/>a generated TLS host DLL"]
  entry["Entry<br/>DllMain(DLL_PROCESS_ATTACH), dependencies first; FALSE fails the load"]
  map --> reloc --> exports --> imports --> patch --> protect --> pdata --> tls --> entry
```

Unloading runs `DllMain(DLL_PROCESS_DETACH)`, frees the TLS host, deletes the function table and releases the memory,
in reverse initialization order.

**TLS.** Compiled code reads implicit TLS as `gs:[58h][_tls_index]`, an array only ntdll can grow for every thread.
For each image with a TLS directory the loader writes a DLL to the work folder whose `.tls` template is a copy of the
image's relocated template and whose TLS callbacks are thunks: each copies the host's `_tls_index` into the image's
and jumps to the image callback with `rcx` = image base. After `LoadLibrary` of that DLL, ntdll has assigned the slot
and allocates blocks for existing and future threads. ntdll ignores the TLS directory of a DLL without imports, so the
host imports `kernel32!GetLastError`.

**TLS slot 0.** An executable's thread-local accesses always use slot 0, which in this process belongs to the host
executable. The TLS host of a mapped executable therefore swaps the thread's slot-0 pointer for the executable's
block on attach and puts it back on detach; `TlsSlotZeroThreads` does the same for threads that already existed when
the game was mapped (ntdll runs no THREAD_ATTACH for those). `TlsHostTests` checks an early thread.

**Block size.** ntdll sizes the TLS block of a LoadLibrary'd module by its raw template and ignores SizeOfZeroFill,
so the host template carries the image's zero fill and the saved slot-0 pointer as real zero bytes. `TlsHostTests`
checks a new thread's block against its heap allocation.

**Unresolved imports.** Each gets a stub `mov rdx,[rsp]; mov rcx,id; mov rax,handler; jmp rax` in a code heap that is
never writable and executable at once; rdx carries the caller's return address, so the first-call log line names the
call site (`from game_scarlett_master.exe+0x...`). `--unresolved stub` (default) logs the first call and returns 0 or
the module's value; `trap` terminates on the call; `error` fails the load.

## Import resolution

```mermaid
flowchart TD
  unres["unresolved stub (--unresolved)"]
  imp["import module!symbol"] --> shim{"shim for (module, symbol),<br/>a module alias or (*, symbol)?"}
  shim -->|"yes"| bshim["the shim"]
  shim -->|"no"| xbox{"Xbox-only module?"}
  xbox -->|"listed as not implemented"| ni["stub returning the listed value"]
  xbox -->|"any other symbol"| unres
  xbox -->|"no"| img{"image already mapped, or in the search directories<br/>and manual or absent from the PC?"}
  img -->|"yes"| exp{"exported?"}
  exp -->|"yes"| bimg["the image's export; a forwarder resolves again"]
  exp -->|"no"| unres
  img -->|"no"| sys{"LoadLibraryExW from System32<br/>and the export found?"}
  sys -->|"yes"| bsys["the System32 export"]
  sys -->|"no"| unres
```

1. **Shim.** Matched on (module, symbol), then through a module alias, then on ("*", symbol). A module declared
   Xbox-only (`xmem.dll`, `d3d12_xs.dll`, `xgameruntime.dll`, `gameinput.dll`, `acphal.dll`, `chad.dll`, `xapu.dll`,
   `xg_xs.dll`, `xcrdapi.dll`) never falls through: a function listed as not implemented binds to a stub that returns
   its listed value and logs its first call; any other symbol becomes an unresolved stub returning the module's value
   (0 for `xmem.dll`, E_NOTIMPL for the others).
2. **Image mapped by the loader.** An image already mapped, or a module found in the search directories (the
   directory of every loaded image, plus `--search`) that is either manual or not on the PC (no System32 file, no
   implemented API set). By default the manual modules are the shipped MSVC runtime: `msvcp140*`, `vcruntime140*`,
   `concrt140`, `vccorlib140`, `vcomp140`. Forwarders resolve through the same order.
3. **System32.** `LoadLibraryExW(name, LOAD_LIBRARY_SEARCH_SYSTEM32)`, so API sets resolve and a same-named DLL in
   the game folder is never picked up.

The shipped `vcruntime140.dll` is mapped by default because `_CxxThrowException` calls `RtlPcToFileHeader`, which
ntdll answers only for OS-loaded modules; mapping it lets the loader bind that import to its own shim. With
`--system-crt`, SEH still works, C++ exceptions inside a mapped image do not.

## Shims

| Shim | Behaviour |
|---|---|
| `xmem.dll` | `XMemAlloc`: requests of 64 KiB or more, or with a PageSize attribute, from `VirtualAlloc`; others from the aligned native heap, alignment from the attribute bits 24..28 (code n is 2^(n-1), at least 16). `XMemFree` releases what `XMemAlloc` returned and ignores other pointers. `XMemVirtualQuery` fills `MEMORY_BASIC_INFORMATION` and zeroes the 16-byte tail. `XMemGetWorkingSetStatistics` writes total (resident set plus free physical memory) and used (resident set) bytes. `XMemAllocDefault`/`XMemFreeDefault` as `XMemAlloc`/`XMemFree` |
| `xmem.dll` pages | Physical pages are 64 KiB pieces of pagefile-backed sections; a MEM_64K_PAGES reservation is a placeholder range and mapping replaces a 64 KiB placeholder with a view of the page, so pages alias and keep their contents across remaps ([physical-memory.md](physical-memory.md)). Other `XMemVirtualAlloc` calls go to `VirtualAlloc` with MEM_RESERVE/MEM_COMMIT and the low protection byte. `XMemIsToolsMemAvailable` and `XMemTransferMemory` return 0 |
| `d3d12_xs.dll` | `D3D12SerializeRootSignature`, `D3D12SerializeVersionedRootSignature`, `D3D12Create[Versioned]RootSignatureDeserializer` forwarded to the PC `d3d12.dll`; `D3D12XboxCreateDevice` on a desktop device and `D3D12ConfigureVirtualMemoryX` as a no-op ([d3d12x-shim.md](d3d12x-shim.md)); everything else E_NOTIMPL |
| `acphal.dll` | APU heap: `ApuCreateHeap` commits one region for both parts; `ApuAlloc` hands out zeroed, aligned blocks of it (first fit); an APU address is the offset plus 0x10000; `ApuFree`, `ApuIsVirtualAddressValid`, `ApuMapVirtualAddress`, `ApuMapApuAddress` follow. `AcpHalAllocateShapeContexts` hands out the XMA contexts from the heap and `AcpHalCreate` an IAcpHal object that accepts every message; nothing decodes XMA yet ([audio-runtime.md](audio-runtime.md)) |
| `xapu.dll` | the Opus decode queue on the CPU: commands run when enqueued (Concentus), results wait for `XApuGetResultCount` and `XApuDequeueResult` ([audio-runtime.md](audio-runtime.md)) |
| `chad.dll` | XDsp streams on the CPU: a submitted command completes at once through the status record the game polls; no effect runs, the output stays silent ([audio-runtime.md](audio-runtime.md)) |
| `xg_xs.dll` | `XGCreateTextureComputer` returns a texture address computer over the console tiling: layout, tiling, copies in and out ([xg.md](xg.md)); `XGSuggestSwizzleMode` writes 0x100 + a 4 KB or 64 KB mode |
| `xcrdapi.dll` `DStorageGetFactory` | a CPU DirectStorage factory: files through the overlay, a worker thread per queue, overlapped unbuffered reads, zlib chunks inflated into system memory, status arrays; slots the game does not call return E_NOTIMPL logged once ([directstorage.md](directstorage.md)) |
| `XboxBvhBuilder.dll` | the acceleration-structure builder class: prebuild sizes from the desktop device; builds, copies and rehydration logged once and skipped ([d3d12x-shim.md](d3d12x-shim.md)) |
| `amd_fidelityfx_loader_xbox.dll` | the five FidelityFX API functions: forwarded to the PC DLL of `--ffx` with the D3D12.X objects unwrapped, else creation reports no provider and the jitter queries are answered ([middleware.md](middleware.md)) |
| `RtlPcToFileHeader` (any module) | the mapped image containing the address, else the real ntdll function |
| `AddVectoredExceptionHandler` (any module) | registered as asked; the fault reporter of `--run` then moves back in front |
| `terminate` (any module) | logs the native stack, then calls `ucrtbase!terminate` |
| `GetModuleHandle{A,W}`, `GetModuleHandleEx{A,W}`, `GetModuleFileName{A,W}` (any module) | NULL means the main image (`--main`; else the first mapped executable, else the first `--load`); names, handles and addresses of mapped images answer with the mapping; truncation follows Windows (size-1 characters, result size, `ERROR_INSUFFICIENT_BUFFER`); everything else goes to kernel32 |
| `LoadLibrary{A,W,ExA,ExW}` (any module) | a mapped image: its base, reference counted; an Xbox-only module: a read-only page with a minimal PE header (a virtual module); a manual module or a DLL in the search directories, by name or by a path inside one: mapped now; data-file loads and the rest: the OS |
| `GetProcAddress` (any module) | mapped image: its exports; virtual module: the shim table (unknown name: NULL, error 127); OS module: the "*" shim of that name if there is one, else the real export |
| `FreeLibrary` (any module) | mapped image: reference count down; an image first mapped by `LoadLibrary` and imported by no other image is unloaded at 0; virtual module: TRUE |
| `CreateFile{W,A}`, `CreateFile2`, `GetFileAttributes{W,ExW}`, `fopen`, `_wfopen`, `_fsopen`, `_wfsopen`, `_open`, `_wopen` (any module) | the console package drive and the file overlay (below), then the real function; an ANSI call that is redirected opens the mod file through the wide function |
| `XGameRuntimeInitialize*`, `XGameRuntimeIsFeatureAvailable` | succeed; every feature available except XAppCapture, XSpeechSynthesizer and XGameStreaming |
| `XTaskQueue*` | Manual, ThreadPool, SerializedThreadPool and Immediate ports; composite queues; delayed callbacks; waiters (re-armed after each signal); monitors; terminate (pending callbacks run with `canceled = true`); duplicate and close reference counted; a process queue (ThreadPool/ThreadPool) created on first use |
| `XAsync*` | Begin, Schedule, Complete, GetStatus (with wait), GetResultSize, GetResult (identity and buffer checked), Cancel, Run; DoWork on the work port, the completion routine on the completion port, Cleanup once |
| `XUser*` | one signed-in offline user "Player" (fixed XUID); add, duplicate, close, find (by id, local id or any device), compare, gamertag, state, adult age group, every privilege granted (so `XUserResolvePrivilegeWithUi*` completes S_OK without UI); the controller picker answers the first XInput gamepad's GameInput device id; the audio endpoint is the PC's default communications device (MMDevice id); change, device-association and endpoint events register and never fire; never signing out; `XUserGetTokenAndSignature*` completes with HRESULT_FROM_WIN32(ERROR_NETWORK_UNREACHABLE) (no Xbox services token) |
| `XGameSave*`, `XGameSaveFiles*` | folders under `--save-dir`: `saves\<xuid>\<configId>\<container>\<blob>`, names %-escaped; updates staged and written per blob through a temporary file, one update, read or delete at a time, a move another process refuses (a scan holding the blob) tried again for 1 s, a failed update logged with its error (the game shows its could-not-autosave dialog for one); sync and async reads, enumeration, deletes; 256 MB quota, also for the save-files folder. A read lays out `XGameSaveBlob[n]`, the data, then the names, packed; a buffer with room for the blobs and their data only still reads (the names then point at copies the loader keeps). Each call is logged with its container, names, sizes and result |
| `XPackage*` | one installed game package at the package root with the identity from `MicrosoftGame.config`; mount returns the package root; chunks ready; installation monitors at 100 %, and a callback registered with `XPackageRegisterInstallationProgressChanged` runs once on the monitor's queue (completion port; the async block's queue for `XPackageInstallChunksAsync`), since the game reads the progress of a chunk install only inside that callback; `XPackageInstallChunks[Async]` completes at once with such a monitor; `XPackageChangeChunkInstallOrder` S_OK; `XPackageUninstallChunks` HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED), `XPackageUninstallPackage` false; no DLC, no features, nothing to download, no install writes |
| `XStoreCreateContext`, `XStoreQueryGameLicense*` | an active, full, never-expiring license for the game itself: `XStoreGameLicense` (104 bytes) with the SKU at 0x00, `isActive` 0x12, `isTrialOwnedByThisUser`/`isDiscLicense`/`isTrial` 0x13..0x15 (all false), trial id 0x1C (empty), expiration 0x60 (INT64_MAX); the game reads 0x00, 0x13..0x15, 0x1C and 0x60 |
| other `XStore*` the game calls | an unreachable store; no license or entitlement is ever reported. `XStoreAcquireLicenseFor{Package,Durables}*`, consumable balance and fulfillment, user collections/purchase ids and package downloads complete with E_GAMESTORE_NETWORK_ERROR (0x89245301) and no handle; `XStoreIsLicenseValid` false; entitled/associated product queries return an empty one-page query handle; the update query finds no updates; purchase, product page and redeem UI end with E_ABORT; `XStoreQueryPackageIdentifier` maps only the game's store id; license-changed and license-lost events register and never fire |
| `XSystem*`, `XThread*`, `XGameGetXboxTitleId`, `XGameEventWrite`, `XError*`, `XPersistentLocalStorage*` | device type 7 (Series X) unless `--device-type`; fixed console and sandbox ids; app-specific device id: Base64 SHA-256 of title id and PC name; any non-null handle valid; time sensitivity per thread; title id from the config; events dropped; local storage in `--save-dir\localstorage`, a space prompt succeeds when the space is free, else E_ABORT |
| `XGameUi*` | no system UI: dialogs complete through XAsync as if closed at once; S_OK for achievements, profile card, invites, error and state share; the message dialog answers its cancel button; the player picker picks nobody; text entry and web sign-in end with E_ABORT |
| `XNetworking*` | connectivity hint: network initialized, cost unrestricted, level None (`--network offline`) or InternetAccess (`--network sealed-online`; `--network-level` overrides); sealed online each connectivity-change callback runs once on its queue right after it registers, offline never; preferred UDP port 3074 (sync and async); the port-change event registers and never fires; `XNetworkingQuerySecurityInformationForUrl*` completes and `XNetworkingVerifyServerCertificate` fails (closed) with HRESULT_FROM_WIN32(ERROR_NETWORK_UNREACHABLE): the request handle belongs to the game's HTTP stack and no request is live offline |
| `XDisplay*` | HDR: Enabled with the display's luminance when the primary display's desktop runs HDR10 (DXGI `GetDesc1`), else Disabled; a timeout deferral holds a "display required" power request |
| `XClosedCaption*`, `XHighContrastGetMode`, `XSpeechSynthesizer*` | captions white on black at scale 1, enabled as the game last set; high contrast from the Windows setting; no voices; `XSpeechSynthesizerCreate` HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED), so no synthesizer or stream handle exists and the calls taking one return E_INVALIDARG |
| `XLaunchUri`, `XLaunchRestartOnCrash`, `XLaunchNewGame`, `XGameInvite*`, `XGameActivation*`, `XGameProtocol*` | an http(s) URI opens in the browser, others are logged; restart arguments recorded; a new-game launch is logged and the game keeps running; invite, activation and protocol events register and never fire |
| `XAppCaptureTakeScreenshot` | HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED) |
| `gameinput.dll` `GameInputCreate` (also ordinal 1, how the executable imports it) | an IGameInput over XInput, the keyboard, the mouse and a keyboard-and-mouse virtual gamepad (below); also registered as `xgameruntime.dll!GameInputCreate` for the thunk ABI table |
| other `xgameruntime.dll` functions of the public headers | not implemented: E_NOTIMPL, E_GAMESTREAMING_NOT_INITIALIZED for game streaming, or 0 for bool, count and void functions; first call logged |

Of the 365 named thunks in `libHttpClient.GDK.dll`, 154 have a shim and 211 a not-implemented entry, so each one returns
a deliberate value (before this table grew: 88 shims, 186 entries, 91 left to the module default). Of the 416 thunks of
the PC GDK 261000 library, 247 have a shim; the game calls 161 of them, all shimmed. The library has no XAchievements, XUserStats, XThread affinity, XMemory or clock
functions; achievements and stats are Xbox services that titles reach over HTTP.

The GDK shims also answer for any `api-ms-win-*gaming*` or `ext-ms-win-*gaming*` module name, for symbols starting
with `X`; other functions of those API sets go to System32.

A shim that reports a last error is entered through a generated wrapper that writes `TEB.LastErrorValue` after the
managed method returns, because the runtime's return path resets the value a managed `SetLastError` set. The wrapper
copies up to 8 stack arguments (the fifth and later) into its own call.

## Network seal

No connection leaves the process, whatever `--network` says: WinHTTP, Winsock and libHttpClient fail inside it.
Details: [platform.md](platform.md#network-seal).

## Code patches

`--patches <file or folder>` (repeatable) reads patch files; a folder contributes its `*.fspatch` files in name
order. A `[name]` line starts a patch, `key = value` lines describe it, `#` starts a comment.

| Key | Meaning |
|---|---|
| `module` | image file name (required) |
| `sha256` | SHA-256 of the image file; another build skips the patch |
| `enabled` | `true` (default) or `false` |
| `description` | free text |
| `pattern` | hex bytes separated by spaces, `??` for any byte (required) |
| `matches` | how many matches the pattern must have, default 1; each one is patched |
| `offset` | from the start of a match to the first written byte; decimal, `0x` hex, may be negative; default 0 |
| `bytes` | the replacement bytes |
| `jump` | `module!symbol` of a shim; writes `mov rax,<shim>; jmp rax` (12 bytes) |

Exactly one of `bytes` and `jump` is given. A jump target is looked up like an import (module, alias, then `*`), so
`jump` sends a game function to any shim, for example one written for raw mouse input.

```
# Bink2Scarlett.dll: BinkUtilCPUs is mov eax,7; ret
[twelve-cpus]
module = Bink2Scarlett.dll
description = report 12 CPUs
pattern = B8 07 00 00 00 C3 CC ?? ?? ?? ?? ?? ?? ?? ?? ?? F7 DA
offset = 1
bytes = 0C
```

Patches run in the order given, after relocation and import binding and before section protection, TLS and
`DllMain`. The pattern is searched over the whole mapped image. Each patch is logged as `applied` (with the written
offsets), `skipped` (disabled, or a different SHA-256) or `failed` (not found, a different match count, a write
outside the image, an unknown shim). A skipped or failed patch writes nothing.

## File overlay

`--mods <dir>` (repeatable) adds a mod folder; the first given has priority. When mapped code opens a path inside the
package root (`--package-root`, else the main image's directory) through one of the file shims, the loader takes the
path relative to the root and opens the same relative path in the first mod folder that contains that file. Paths
outside the root, and files no mod folder has, open unchanged. `\\?\` prefixes and relative paths are resolved first.
Each redirect is a detail line in the log (`[overlay] CreateFileW("...") -> "..."`), and with a log file every path
the file shims see is one (`[file] GetFileAttributesW("...")`).

The console mounts the game package as drive `G:`; a path starting with `G:\` is mapped to the package root before the mod
folders are consulted.

Directory listings (`FindFirstFile*`) are not merged: a file only a mod folder has opens, but is not listed.

## The GDK thunk ABI

GDK titles reach every `X*` function through `QueryApiImpl` and a COM-style vtable call; the loader answers both from
a table of (class, interface, slot, function). Layout and the table file: [platform.md](platform.md#the-thunk-abi-in-the-loader).

## GameInput

The loader answers the GameInput API itself with a keyboard-and-mouse gamepad and scripted input: [input.md](input.md).

## Running it

To boot the game from a dump, use `fivestar run <dump>` ([running.md](running.md)): it builds the shaders and
picks these options. The loader runs on the JIT; a NativeAOT build compiles but cannot run the game
([aot.md](aot.md)). The loader on its own:

```powershell
dotnet build FiveStar.slnx
$dump = "<your dump folder>"
fivestar-loader --load $dump\XboxBvhBuilder.dll --load $dump\Bink2Scarlett.dll --call all --unload --log run.log
```

A log opens with the run's identity (`RunIdentity`): the loader's build, whose version carries the commit it was built
from, the .NET version and the whole command line, so a log says which build and which options (skipped pipelines,
guards, the shader backend chosen) shaped what it shows. The shader backend and its validator are named again when
the first program is made (`[d3d12_xs] programs made on demand with ...`).

One line per option; the page in the last column has the mechanism. `fivestar-loader --help` prints the same list.
"Off" options are switches; a value in the default column is what runs without the option.

### Load and run

| Option | Default | Does | Page |
|---|---|---|---|
| `--load <dll>` | - | maps an image (repeatable) | [above](#loading-an-image) |
| `--run`, `--run-timeout <s>` | off | runs the main executable's entry point; after s seconds reports the main thread and exits (code 3) | [debugging](debugging.md) |
| `--exit-when-done [n]`, `--exit-after-present <n>` | off | ends a run n presents (30) after every requested capture is written, or after present n | [running](running.md#ending-a-run-by-itself) |
| `--call <export>`, `--call all`, `--list-safe-calls` | - | calls inspected exports of the loaded images; lists the call recipes | |
| `--main <name>`, `--patch-peb` | first mapped exe | the image that plays the process executable; also point the PEB at it | |
| `--manual <a.dll,...>`, `--system-crt`, `--search <dir>` | shipped CRT mapped | which modules this loader maps itself and where it looks for them | [above](#import-resolution) |
| `--unresolved stub\|trap\|error` | stub | what an unresolved import does when called | [above](#loading-an-image) |
| `--no-entry`, `--no-exports`, `--unload`, `--no-shim <mod!func>` | - | skip DllMain; do not list exports; unload at the end; disable one shim | |
| `--work-dir <dir>`, `--log <file>`, `-v` | `<exe dir>\work` | generated files; the full log; a verbose console | |
| `--cpu host\|intel` | host | intel: report the AMD-only instructions as missing and self-test their emulation | [cpu](cpu.md) |
| `--classify <file>`, `--classify-out <file>` | - | classifies `module!symbol` lines through the shim table (for `fivestar exe analyze`) | [exe intake](exe-intake.md) |
| `--patches <path>`, `--mods <dir>` | none | code patch files; mod folders laid over the package root | [above](#code-patches) |

### Package, platform and input

| Option | Default | Does | Page |
|---|---|---|---|
| `--package-root <dir>`, `--save-dir <dir>` | image folder; `%LOCALAPPDATA%\FiveStar\GdkData\<TitleId>` | the package root and the save root | [platform](platform.md) |
| `--gdk-abi <file>` | from an installed PC GDK | the XGameRuntime thunk table | [platform](platform.md) |
| `--device-type <n>` | 7 (Series X) | what XSystemGetDeviceType reports | [platform](platform.md#device-type) |
| `--network offline\|sealed-online`, `--network-level <l>` | offline | what XNetworking reports; traffic is sealed in every mode | [above](#network-seal) |
| `--input <file>` | built-in mapping | the keyboard-and-mouse gamepad mapping | [above](#gameinput) |
| `--input-script <file>`, `--screens <file>`, `--allow-real-input` | script input only | timed key presses and screen blocks; the learned screens; let the real keyboard and mouse through too | [below](#running-the-executable) |
| `--ffx <dll>` | no provider | the PC FidelityFX DLL the game's FidelityFX calls go to | [middleware](middleware.md) |
| `--xdsp-convolution`, `--audio-capture <wav>`, `--desktop-timers` | silence; off; 1 ms timers | run the XDsp convolution; record what the game plays; keep 15.6 ms timer ticks | [audio runtime](audio-runtime.md) |
| `--bcpack-tables <file>`, `--bcpack-missing placeholder\|fail` | none; placeholder | the BCPack tables; what a page without a decoder becomes | [textures](textures.md#bcpack-tables) |
| `--frame-rate 30\|60\|uncapped` | 30 | the frame events' interval and vsync | [present](d3d12x-present.md#options) |
| `--output WxH` | the game's setting | the title renders and presents at one of its modes (build 1.0.2.1) | [vtables](d3d12x-vtables.md#options) |
| `--fixed-frame-clock` | off | a test tool: the title's frame clock steps 1/30 s per game frame (its two counter reads at +0x22266a1 and the timers' at +0x2212daf read a virtual count), so the camera and the cutscene's characters within a shot match between boots; shot starts, audio, streaming, the hang watchdog, ambient traffic and the loader keep real time, and the sample line gives the drift (build 1.0.2.1) | [debugging](debugging.md#the-same-cutscene-moment-in-two-boots) |
| `--present-test` | off | presents moving colour bars instead of the game's frame | |

### Programs and pipelines

| Option | Default | Does | Page |
|---|---|---|---|
| `--shader-dir <dir>`, `--translated-dir <dir>` | none | extracted FSSM programs (enables pipelines); programs translated ahead | [pipelines](d3d12x-pipelines.md) |
| `--program-cache <dir>`, `--no-on-demand`, `--shader-jobs <n>` | `<work-dir>\program-cache` | programs made on first use: their cache, off, their threads | [programs on demand](programs-on-demand.md) |
| `--shader-backend dxil\|dxc`, `--dxc <path>` | dxil | the compiler of programs made on first use | [DXIL backend](dxil-backend.md) |
| `--shader-overrides <dir>` | none | hand-written HLSL or DXIL replacing a program's translation | [shader translation](shader-translation.md#replacing-a-translation) |
| `--loop-caps victory\|default\|c,g,p` | default | loop caps of translated programs; part of the cache identity | [shader translation](shader-translation.md#loop-guard) |
| `--no-typed-image-views` | on | integer views read as `float4` again; part of the cache identity | [GPU resources](gpu-resources.md#options) |
| `--shared-exponent-programs <text,...>` | `indirect_diffuse_lighting~` | programs that filter R9G9B9E5 light in R32_UINT themselves | [GPU resources](gpu-resources.md#options) |
| `--pipeline-cache <dir>`, `--no-pipeline-cache` | `<work-dir>\pipeline-cache` | the disk cache of built pipelines | [disk cache](pipeline-disk-cache.md) |
| `--warm-pipelines <rpf>` with `--warm-used-only`, `--warm-load-cached`, `--warm-retry-failures`, `--warm-jobs`, `--warm-processes`, `--warm-step`, `--warm-match` | - | no game: builds pipelines into the disk cache | [warm-up](pipeline-disk-cache.md#warm-up) |
| `--prebuild-jobs <n>` | 0 | threads that build earlier boots' uncached pipelines from device creation | [pipelines](d3d12x-pipelines.md) |
| `--max-driver-compiles <n>`, `--compile-ceiling <GB>` | by RAM; none | how many large driver compiles run at once and under what memory | [pipelines](d3d12x-pipelines.md#stand-ins) |
| `--host-pipelines` | off | pipelines over 2 MB of DXIL are built first in a limited child process | [pipelines](d3d12x-pipelines.md#stand-ins) |
| `--wait-pipelines <name,...>`, `--no-lighting-waits` | lighting waited for | stand-ins waited for at first use instead of skipped | [pipelines](d3d12x-pipelines.md#stand-ins) |
| `--skip-pipelines <text,...>`, `--no-draws` | none | pipelines that stay stand-ins; no pipeline at all (CPU frame only) | [pipelines](d3d12x-pipelines.md#held-pipelines) |
| `--driver-background-work`, `--no-shader-table-guard` | work off, guard on | the driver's background recompiles; the guard on its shader table | [pipelines](d3d12x-pipelines.md#driver-shader-table) |
| `--raytracing`, `--raytracing-gpu`, `--rt-traversal` | off | the BVH builder's CPU paths; its pipeline inventory; run the traversal programs | [raytracing](raytracing.md) |
| `--rt-ambient ...`, `--no-rt-stand-ins`, `--rt-stand-ins-reach` | scene share 1 | what stands in for held ray-tracing passes | [RT stand-ins](rt-stand-ins.md#options) |

### Graphics behaviour

| Option | Default | Does | Page |
|---|---|---|---|
| `--no-depth-twins` | on | depth-plane UAVs are null views instead of colour twins | [GPU resources](gpu-resources.md#depth-twins) |
| `--no-class-depth-bounds` | on | the tiled lighting keeps its depth EQUAL class test | [GPU resources](gpu-resources.md#depth-twins) |
| `--typeless-targets` | off | GPU-written 8-bit UNORM textures made typeless | [GPU resources](gpu-resources.md) |
| `--no-texture-convert-once`, `--no-gpu-detile`, `--texture-refresh-wait` | on, on, off | how textures over game memory are refreshed | [GPU resources](gpu-resources.md#options) |
| `--keep-unmapped-textures`, `--kept-aliases <n>`, `--unmapped-view-budget <MiB>`, `--no-deferred-views` | off, 1, 1024, on | lifetime of textures over unmapped or reused memory; views past the budget written once their memory is mapped | [GPU resources](gpu-resources.md) |
| `--no-map-readback` | on | a Map of a small GPU-written target leaves the game's memory as it is | [GPU resources](gpu-resources.md) |
| `--trace-shadows` | off | logs each R9G9B9E5 shadow's first copies | [GPU resources](gpu-resources.md#options) |
| `--mirror-table-records full\|<n>`, `--no-mirror-table-reach`, `--no-mirror-at-submission`, `--mirror-whole-heap` | 64, reach on, on, off | how descriptor-table records are mirrored | [binding](d3d12x-binding.md#options) |
| `--user-data-constants`, `--no-window-guard` | off | user data as root constants; no guard on window stores | [binding](d3d12x-binding.md#options) |
| `--address-uavs bound\|null\|off` | bound | buffer UAVs the game makes at an address (device slot 71): bound, null views, or the call does nothing | [vtables](d3d12x-vtables.md#device-slots) |
| `--indirect-gather`, `--indirect-gather-relaxed`, `--indirect-batch`, `--no-indirect-batch`, `--indirect-work-budget <n>`, `--no-clamp-enhanced-barriers`, `--mesh-launch` | gather off | how indirect arguments are bounded before they run | [indirect](d3d12x-indirect.md#options) |
| `--direct-indirect off\|<text,...>` | `PS_Deferred,PS_TexturedDeferred,CascadeShadows` | mesh ExecuteIndirects of the named pipelines run on the game's own records, unclamped, while no work was skipped for a pipeline still being built; with every mesh pipeline named a boot drew a stretched band in 2 of 40 frames, so the others stay clamped | [indirect](d3d12x-indirect.md#direct-records) |
| `--release-waits` with `--keep-all-waits`, `--keep-waits`, `--keep-waits-at-present`, `--present-wait-idle <ms>`; `--watch-all-waits`, `--no-split-at-waits` | waits held | memory-wait tests | [submission](d3d12x-submission.md#options) |
| `--table-census` | off | view records the game rewrites between binds, submissions and the GPU's execution | [diagnostics](d3d12x-diagnostics.md) |
| `--mesh-record-census` | off | mesh records counted by their second and third counts, per pipeline and indirect path | [diagnostics](d3d12x-diagnostics.md) |
| `--serialize-queues`, `--retire-waits-all-queues` | off | cross-queue ordering tests | [submission](d3d12x-submission.md#options) |
| `--empty-indirect-after-skip`, `--draw-all-quad-masks` | off | tests of what skipped or masked work does to later work | [pipelines](d3d12x-pipelines.md#stand-ins) |
| `--gpu-keep-awake`, `--gpu-keep-awake-turns` | off | a small looped dispatch keeps the GPU's clocks up; lost the device on one card | [present](d3d12x-present.md#options) |
| `--no-gpu-timeout` | off | the game's queues without the GPU timeout | |
| `--force-cull-none <text>`, `--depth-func-override <text=Func;...>` | none | override culling or the depth test of named pipelines (a check) | [GPU resources](gpu-resources.md#options) |

### Memory

| Option | Default | Does | Page |
|---|---|---|---|
| `--min-free-memory <GB>`, `--max-commit <GB>` | none | end the run when memory runs short | [debugging](debugging.md#memory-map) |
| `--section-heap-budget <GB>`, `--in-place-window <MB>`, `--evict-windows` | GPU budget; 1024; off | how much game memory is opened to the GPU and how | [physical memory](physical-memory.md#gpu-visibility) |
| `--reserve-gpu-system-memory <GB>` | 0 | holds GPU system memory to imitate a smaller machine | [physical memory](physical-memory.md#options) |
| `--bar-graphics-memory`, `--no-bar-graphics-memory`, `--bar-graphics-memory-mib <n>` | on | the write-combined graphics heap in video memory at the game's address | [physical memory](physical-memory.md#options) |
| `--bar-pool-pieces`, `--no-bar-pool-pieces` | on | the GPU-writable pieces of the game's placeholders the CPU writes and does not read back (the GPU pool's 100 MiB and 47 MiB ones) in video memory at their address | [physical memory](physical-memory.md#options) |
| `--plain-video-pages`, `--no-plain-video-pages`, `--plain-video-pages-part <offset>:<bytes>` | on | the 1.6 GiB range the game's compute passes write in plain video memory | [physical memory](physical-memory.md#options) |
| `--local-memory-cap <MiB>` | none | reads the GPU's local budget as a smaller card's (the video-memory homes' fallback) | [physical memory](physical-memory.md#options) |
| `--gpu-upload-heaps`, `--vram-twin-ceiling ...` | off | measurements of video-memory homes | [physical memory](physical-memory.md#options) |
| `--memory-census <file>`, `--memory-census-guards <n>` | off; 64 | who reads and writes each 64 KiB block of game memory | [physical memory](physical-memory.md) |
| `--memory-map <s>` | off | logs the private memory by owner every s seconds | [debugging](debugging.md#memory-map) |

### Diagnostics

| Option | Default | Does | Page |
|---|---|---|---|
| `--sample-threads <s>`, `--profile-threads`, `--cpu-sample <ms>[:<s>]`, `--profile-managed <start>[:<s>]` | off | call counts and stacks; where CPU time goes | [debugging](debugging.md#which-option-for-which-question) |
| `--trace-system`, `--trace-module <dll>` | off | the call trace also records System32 or a mapped image | [debugging](debugging.md) |
| `--frame-log <n>`, `--gpu-timings`, `--gpu-timings-pipelines`, `--frame-timeline <file>[@<present>|@screen:<name>[:<frames>]]` | off | the CPU and GPU side of frames; the timeline as a trace-event file | [debugging](debugging.md#which-option-for-which-question) |
| `--stability-gate` | off | exit code 4 when the boot ends with a hard row of the stability report above 0 | [debugging](debugging.md#stability-report) |
| `--d3d12-debug`, `--d3d12-gpu-validation`, `--d3d12-dred` | off | the D3D12 debug layer, GPU validation, DRED | [debugging](debugging.md) |
| `--aftermath [dir]` with `-dll`, `-markers`, `-resources`, `-shader-info`, `-selftest` | off | Nsight Aftermath GPU crash dumps | [debugging](debugging.md#aftermath) |
| `--d3d12-breadcrumbs`, `--d3dkmt-watch`, `--d3d12-trace-queues`, `--d3d12-skip <i:n,...>` | off | name the work a stalled queue hangs in; who removes the device; bisect slots | [debugging](debugging.md#which-option-for-which-question) |
| `--capture-dir <dir>`, `--capture-presents <n,...>`, `--script-capture-run <n>` | none; 60,300,900,1500; 1 | presents read back as PNG | [debugging](debugging.md) |
| `--dump-frame <n\|world[+n]\|Ns>` with `-dir`, `-max`, `-filter`, `-min-width` | off | every pass's targets of one frame as PNGs | [debugging](debugging.md#which-option-for-which-question) |
| `--pix-capture <n,...>`, `--pix-capture-dir <dir>` | off | PIX GPU captures of chosen presents | [debugging](debugging.md#which-option-for-which-question) |
| `--capture-dispatch <t>[@n\|@pN[:n]]`, `--capture-dispatch-dir <dir>`, `--capture-dispatch-cap <MiB>`, `--capture-dispatch-keep <a>+<n>,...` | off; 768; none | captures one compute dispatch or mesh draw for `fivestar shader replay`; the cap is what one capture keeps, before and after together; kept ranges (hex) pass it | [debugging](debugging.md#which-option-for-which-question) |
| `--d3d12-trace-draws` with `--d3d12-trace-pipeline`, `--d3d12-probe-traced`, `--d3d12-trace-records`, `--d3d12-describe-views`, `--log-draws`, `--census-passes` | off | the draw trace: what draws bind and what their targets hold | [diagnostics](d3d12x-diagnostics.md#readback-aids) |
| `--d3d12-watch-target WxH:format`, `--d3d12-watch-limit <n>`, `--d3d12-watch-rendered` | off | reads a target back after every pass that writes it | [debugging](debugging.md#which-option-for-which-question) |
| `--log-skips <name,...>` | off | logs each first use and skipped draw of named stand-ins | [pipelines](d3d12x-pipelines.md#stand-ins) |
| `--probe-pipeline <text>` | off | programs made with probe code that reports what they compute | [debugging](debugging.md#which-option-for-which-question) |
| `--d3d12-nan-scan <t>`, `--d3d12-nan-scan-dwords <o>:<n>` | off | finds draw inputs holding NaN or Inf | [debugging](debugging.md#which-option-for-which-question) |
| `--trace-views <t>`, `--trace-exposure <n>`, `--texture-state-dump <file>@<present>` | off | what table records resolve to; the exposure values; texture states | [debugging](debugging.md#which-option-for-which-question) |
| `--snapshot-self-check <n>[,<text>...]`, `--check-view-liveness`, `--check-null-addresses` | off | compare the loader's copies of title data with title memory; check bound views and addresses | [debugging](debugging.md#which-option-for-which-question) |
| `--watch-address <hex>[:bytes]\|texture:WxH:format` | off | logs what reaches a console range or the textures of a shape | [GPU resources](gpu-resources.md) |
| `--watch-transient`, `--trace-pool-stores` | off | follow the game's transient-memory pool; trace programs' stores into it | [debugging](debugging.md#transient-pool-watch) |
| `--watch-hang`, `--watch-movies`, `--watch-decorations`, `--log-file-reads <text,...>` | off | follow the game's hang watchdog, Bink movies, decoration atlas and file reads | [debugging](debugging.md#hang-watchdog) |

Accepted without effect, for old command lines: `--typed-image-views`, `--depth-twins`, `--mirror-table-records reach`,
`--clamp-enhanced-barriers`, `--texture-convert-once`, `--ring-pinning`. Internal, set by the loader's own child
processes: `--record-audio`, `--warm-shard`, `--pipeline-host`.

The output lists the images, an import table per image and module, the totals and the exports. Tests:
`dotnet test tests/FiveStar.Loader.Tests`; with `FIVESTAR_DUMP` set to the dump folder they also load the six Xbox
DLLs (825 imports, none unresolved), run the inspected exports and read the package identity.

## Running the executable

`--run` runs the main executable after loading, with a call trace and a fault reporter around it
([debugging.md](debugging.md#running-the-executable)). `--input-script` drives it with timed key presses and screen
blocks ([input.md](input.md#input-script)).

## Call cost

`dotnet run -c Release --project benchmarks/FiveStar.Benchmarks -- --filter * --job short` (BenchmarkDotNet short job,
3 iterations; Ryzen 9 7950X3D, .NET 10.0.7):

| Path | Mean | Allocated |
|---|---:|---:|
| native to native (`mov eax,7; ret`), the baseline | 3.0 ns | 0 |
| native to shim (`XSystemGetDeviceType` through its IAT pointer) | 6.5 ns | 0 |
| a GDK call as the game makes it: `QueryApiImpl`, the slot through the drop-this thunk, `Release` | 58 ns | 0 |
| XTaskQueue submit and dispatch of a no-op on a manual queue | 58 ns | 0 |
| XAsync round trip: `XAsyncRun`, work and completion dispatched on a manual queue, `XAsyncGetStatus` | 308 ns | 576 B |
| a callback submitted to a thread-pool queue, waited for until a pool thread ran it | 841 ns | 56 B |
| `XMemAlloc` and `XMemFree` of 64 bytes | 74 ns | 56 B |
| a D3D12.X wrapper call forwarded to the desktop slot by the generated thunk (direct desktop call: 3.1 ns) | 3.3 ns | 0 |
| the same thunk unwrapping a wrapped argument in rdx | 5.0 ns | 0 |
| the same forward as a managed `[UnmanagedCallersOnly]` handler | 12.2 ns | 0 |

Most of the thunk path is `QueryApiImpl`'s lookup of the (clsid, iid) object under a lock; the shim behind it is the
6.5 ns path.

## Unknown

- The signatures of `XThreadVerifyNotTimeSensitive` and `XPackageGetIdentifier`, which the PC library exports but no
  public header declares (the first is answered with S_OK, the second is not implemented).
- Whether the console reports connectivity level None or LocalAccess when Xbox services are unreachable, and whether
  it runs a connectivity-change callback at registration (sealed online runs each once).
- The names of console-only thunks the PC GDK lacks (43 in `libHttpClient.GDK.dll`, most of them XUser through a
  console-only interface id), and the API-set names the game imports GDK functions from (the alias is a pattern).
- Signatures inferred from call sites: `InitializeApiImpl*`, `QueryApiImpl`, `XErrorReport`, `XMemVirtualQuery`,
  every `acphal.dll`, `chad.dll` and `xapu.dll` function, both `xg_xs.dll` functions and the texture computer's
  slots ([xg.md](xg.md)); the meaning of the `XMemVirtualQuery` tail (+0x30); the XALLOC attribute layout; the second
  argument of `ApuIsVirtualAddressValid`. The xmem page functions are in [physical-memory.md](physical-memory.md).
- Audio unknowns are in [audio-runtime.md](audio-runtime.md), DirectStorage ones in [directstorage.md](directstorage.md).
- XUser and XGameSave error HRESULT values; the members of `XPackageDetails` after `installing`; the
  array sizes of `XSystemAnalyticsInfo`; the member order of
  `XPersistentLocalStorageSpaceInfo`; what the console returns as package identifier.
- `XGameRuntimeInitializeWithOptions` options; waiters re-arming after each signal; `XGameSaveGetContainerInfo` on a
  missing container (S_OK, no callback).
- D3D12.X beyond the device ([d3d12x-shim.md](d3d12x-shim.md)), and whether its root-signature versions and flags match the PC ones.
- Overrides of files inside `.rpf` archives: the archive file table is encrypted, so the overlay works on whole files
  only. Which functions the game executable opens its files with.
- GameInput on the console: the reading semantics (kind filter, the history depth, when readings are added) and
  whether FindDeviceFromId also finds disconnected devices. The slots, kinds, key and gamepad state sizes and the
  device id offset the executable uses match v0.
