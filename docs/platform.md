# Platform files

The package's non-game files: the shipped DLLs, the OS volume `gameos.xvd` and `microsoft_gameconfig.bin`, the
compiled `MicrosoftGame.Config`. `fivestar platform` reads their headers.

## Package contents

| File | What it is |
|---|---|
| `layout_*.xml` | Install chunks: 1000-1014 base game (1001 exe, 1002 DLLs, 1003 all base `.ttpf`, then one RPF per chunk), 3000-3008 `pack\*`, 3009 `Marker=Launch` |
| `microsoft_gameconfig.bin` | Registry hive (`regf`) compiled from `MicrosoftGame.Config` |
| `gameos.xvd` | OS volume (XVD, encrypted); not game data |
| `Catalog000.bin` | Data-only PE with an encrypted payload; not game data |
| `*.dll` | Runtime and middleware modules |

## PE modules

Read per the PE/COFF specification: COFF header, optional header (PE32 or PE32+), data directories 0 (exports),
1 (imports), 2 (resources), 6 (debug), 13 (delay imports), section table.

| Table | Entry | Fields |
|---|---|---|
| Imports | 20 bytes | lookup table RVA, time stamp, forwarder chain, name RVA, address table RVA; ends at an all-zero entry |
| Delay imports | 32 bytes | attributes (bit 0: RVAs, else virtual addresses), name, module handle, address table, name table, ... |
| Thunk | 4 or 8 bytes | Top bit: import by ordinal (low 16 bits); else RVA of `{u16 hint, name}` |
| Debug | 28 bytes | type at +12 (2 = CodeView), size at +16, file offset at +24; CodeView `RSDS` has the PDB path at +24 |

Ordinal-only imports of `oleaut32.dll` are shown by name (SysAllocString = 2 ... VariantCopy = 10).

## XVD header

At file offset 0x200, field layout of the public xvdtool `XvdHeader`:

| Offset | Size | Meaning |
|---|---|---|
| 0x00 | 8 | `msft-xvd` |
| 0x08 | 4 | Volume flags |
| 0x0C | 4 | Format version |
| 0x10 | 8 | Creation time (FILETIME) |
| 0x18 | 8 | Drive size |
| 0x20 | 16 | VDUID |
| 0x30 | 16 | UDUID |
| 0x40 | 32 | Top hash block hash |
| 0x60 | 32 | Original XVC data hash |
| 0x80 | 4 | Type (0 fixed, 1 dynamic) |
| 0x84 | 4 | Content type |
| 0x88 | 4 | Embedded XVD length |
| 0x8C | 4 | User data length |
| 0x90 | 4 | XVC data length |
| 0x94 | 4 | Dynamic header length |
| 0x98 | 4 | Block size |

## Registry hive

`regf` at 0x00, root key cell offset at 0x24. Cell offsets are relative to 0x1000; each cell starts with an i32 size.

| Cell | Fields |
|---|---|
| `nk` key | flags at +2 (0x20 = Latin-1 name), subkey count +0x14, subkey list +0x1C, value count +0x24, value list +0x28, name length +0x48, name +0x4C |
| `vk` value | name length +2, data length +4 (bit 31 = data inline in the next field), data offset +8, type +0xC, flags +0x10 (1 = Latin-1 name), name +0x14 |
| `lf`, `lh` | u16 count at +2, 8-byte entries from +4 |
| `li`, `ri` | u16 count at +2, 4-byte entries from +4 (`ri` entries are lists) |

## GDK thunk ABI

Every GDK call compiles to a thunk from `xgameruntime.lib`: `QueryApiImpl(&clsid, &iid, &object)`, then a call through
vtable slot n of the object, then `Release` (slot 2). The console and PC libraries use the same ids and slots for the
same functions, so the public PC GDK names the console thunks.

| Source | How the thunks are found |
|---|---|
| `xgameruntime.lib` (PC GDK, `windows\lib\x64`) | each COFF function with a REL32 relocation to `QueryApiImpl`; the GUIDs from the `_GUID_xxxxxxxx_xxxx_...` symbols its `lea rcx/rdx, [rip+...]` refer to (`mov rdx, rcx` when both are equal); the slot from the first `mov rax, [rax+disp]` after the query with disp / 8 ≥ 3 |
| a console module (`gdk-abi`) | the same instruction pattern around a `call`, accepted only for class ids that the library uses |
| a console module (`exe analyze`, no library) | the same pattern with both GUIDs in `.rdata`, accepted only when the `call` goes to the module's query function: the one target most such calls reach |

A module reaches `QueryApiImpl` in one of two ways. The DLLs import it from `xgameruntime.dll`. The game executable
does not import `xgameruntime.dll` at all: it loads it at run time and fetches `QueryApiImpl`, `InitializeApiImpl`,
`InitializeApiImplEx`, `InitializeApiImplEx2` and `XErrorReport` with `GetProcAddress`, and every thunk calls one
in-image function that forwards through the stored pointer (`0x55de048` in `game_scarlett_master.exe`). The thunk
shape is the same in both; the vtable call goes through the control-flow-guard dispatch function. The thunks are
ordinary functions (not inlined), so the game's call sites are the direct calls into them.

The October 2025 PC GDK (2510) has 418 named thunks. `libHttpClient.GDK.dll` (built with the October 2025 GRDK) has 408
distinct thunks by the class-id filter; 365 match by (clsid, iid, slot). The other 43 are console-only, most of them
XUser through interface id `26f3c674-a2fe-44fa-b6c4-a323bc94ff53`. The query-function scan finds 404: the class-id
filter also accepts some of the vtable calls that follow a query. `game_scarlett_master.exe` has 161 thunks (17 class ids) reached
from 358 direct call sites; `XCurl.dll` has 16. The PC GDK 261000 library has 416 named thunks and names all 161 of the
game's.

## Commands

```
fivestar platform imports <dir>         which functions of which DLLs the modules import, system DLLs last
fivestar platform pe      <module> ...  header, sections with entropy, imports, exports, version, PDB, resources
fivestar platform xvd     <file.xvd>
fivestar platform regf    <hive>        every key and value
fivestar platform gdk-abi <xgameruntime.lib> [module ...] [--out file]
```

`gdk-abi` writes the table for `fivestar-loader --gdk-abi` (one `clsid iid slot function` line per library thunk) and,
for each module, its thunks without a name as comments. The GDK is a free download from Microsoft
(github.com/microsoft/GDK, releases); the repository contains no table.

## Unknown

- The XVD fields from 0x2A0 on (printed as hex).
- The `Catalog000.bin` payload.

## Option details

What the loader options of this page do in full; [loader.md](loader.md#running-it) lists every option in one line.

| Option | Meaning |
|---|---|
| `--device-type <n>` | `XSystemGetDeviceType` result. The title does not pick its Series X or Series S profile from it: code linked into it (+0x55deb88) reads `ConsoleMode` under `HKLM\Software\Microsoft\Windows NT\CurrentVersion\OEM` (0x60 Series S, 0x64 Series X), and the one test of the result (+0x75140) asks only whether it is Series S. We do not answer that read, so on a PC the value is missing and the title runs its Series X profile (its 64 MiB back-buffer pool, +0x75420) |

## The thunk ABI in the loader

GDK titles link `xgameruntime.lib`, which loads `xgameruntime.dll`, looks up `InitializeApiImpl`,
`InitializeApiImplEx`, `InitializeApiImplEx2`, `QueryApiImpl`, `UninitializeApiImpl` and `XErrorReport`, and implements
every `X*` call as `QueryApiImpl(&clsid, &iid, &object)` followed by a COM-style call through the object's vtable.
`libHttpClient.GDK.dll` contains this library.

```mermaid
sequenceDiagram
  participant T as GDK thunk in the image
  participant Q as loader QueryApiImpl
  participant O as object for (clsid, iid)
  participant S as shim
  T->>Q: QueryApiImpl(&clsid, &iid, &object)
  alt pair in the --gdk-abi table
    Q-->>T: the object of that pair
  else no table entry
    Q-->>T: REGDB_E_CLASSNOTREG
  end
  T->>O: call through vtable slot n
  alt slot mapped to a function
    O->>S: generated thunk drops this, shifts the arguments
    S-->>T: result
  else unmapped slot
    O-->>T: E_NOTIMPL
  end
  T->>O: Release (slot 2)
  O-->>T: no-op reference count
```

The loader answers `LoadLibraryExW("xgameruntime.dll")` with a virtual module, makes the `InitializeApiImpl*`
functions succeed and logs `XErrorReport`. `QueryApiImpl` builds one object per (clsid, iid) from a table of
`(clsid, iid, slot) -> function name`: slots 0..2 are IUnknown (no-op reference counting), and each mapped slot is a
generated thunk that drops `this` and shifts the arguments one position (integer registers, the stack, `xmm1..3`) into
the named shim. Unmapped slots return E_NOTIMPL. A pair without a table entry returns `REGDB_E_CLASSNOTREG`, and each
requested pair is logged once.

The table is loaded with `--gdk-abi <file>`, one entry per line, `#` starting a comment:

```
# clsid                                  iid                                    slot  function
11111111-2222-3333-4444-555555555555   66666666-7777-8888-9999-aaaaaaaaaaaa   3     XTaskQueueCreate
```

The repository ships no table; `fivestar platform gdk-abi` builds one from the public PC GDK (see
[platform.md](platform.md)). Without `--gdk-abi` the loader reads the newest 64-bit `xgameruntime.lib` under
`Program Files (x86)\Microsoft GDK` the same way; with no GDK it warns and the table stays empty. With an empty table
every thunk fails: `HCInitialize` of `libHttpClient.GDK.dll` returns `0x89240107`, and the executable, whose
`XSystemGetXboxLiveSandboxId` buffer then stays empty, matches none of `RETAIL`, `CERT`, `RKTR.99`, `CERT.DEBUG` or
the `RKTR` prefix and hits an `int3` (RVA `0x3dda76b`).

## Network seal

No connection leaves the process, whatever `--network` says. The executable imports WinHTTP and Winsock (most of
ws2_32 by ordinal), `libHttpClient.GDK.dll` and `XCurl.dll` import WinHTTP; these entry points are shims for every
importer, by name and by ordinal, and `GetProcAddress` on the system DLL hands out the same shims.

| Entry point | Sealed answer |
|---|---|
| `WinHttpConnect` | NULL, ERROR_WINHTTP_NAME_NOT_RESOLVED: no connection handle ever exists |
| `WinHttpOpenRequest`, `WinHttpSendRequest`, `WinHttpReceiveResponse`, `WinHttpReadData`, `WinHttpWriteData`, `WinHttpQueryDataAvailable` | NULL or FALSE, ERROR_WINHTTP_CANNOT_CONNECT |
| `getaddrinfo`, `GetAddrInfoW`, `GetAddrInfoExW`, `GetAddrInfoExA`, `gethostbyname`, `gethostbyaddr` | WSAHOST_NOT_FOUND; `getaddrinfo` and `GetAddrInfoW` of this computer's own name, `""` and `localhost` go to Windows, which answers them from the local interfaces |
| `connect`, `WSAConnect`, `WSAConnectByName{W,A}`, `WSAConnectByList`, `sendto`, `WSASendTo` | SOCKET_ERROR or FALSE, WSAENETUNREACH (WSAHOST_NOT_FOUND for the by-name connects) |
| `listen` | WSAENETDOWN |
| `WSAIoctl` | WSAEOPNOTSUPP, so ConnectEx and WSASendMsg cannot be fetched |
| `HCInitialize` (libHttpClient) | installs a perform function with `HCSetHttpCallPerformFunction`, then runs the library's own; every `HCHttpCallPerformAsync` completes with network error HRESULT_FROM_WIN32(ERROR_WINHTTP_NAME_NOT_RESOLVED) |

Sockets are still created and bound, so a bound UDP port can appear (the game binds 0.0.0.0:3074 once its host-name
lookup succeeds), but nothing can be sent from it. Each blocked target is logged once as
`[network] blocked <function> <host:port | URL>`, each local lookup as `[network] allowed ...`. Session, option,
header and URL-cracking WinHTTP functions stay with the system DLL; they send nothing.

**How the executable reads the hint.** Three call sites; each checks the HRESULT and reads one field.

| Reader | Field | Used for |
|---|---|---|
| "has internet" (RVA `0xf9d80`; false without a call while a global byte flag is set) | level 3 or 4 | an online-state monitor (RVA `0x266ea0`, which flips its online flag on a change), a ten-state machine (RVA `0x3dd4e10`, which without internet records failure reason 12), two more callers |
| "network initialized" (RVA `0x18e7260`, behind `XGameRuntimeIsFeatureAvailable(XNetworking)`) | `networkInitialized` | three callers |
| start-up wait (RVA `0x1cf8f00`) | `networkInitialized` | when false: registers a change callback with an event as context and waits on it, then unregisters |

Levels Unknown, None and LocalAccess therefore take the same branches; only InternetAccess and
ConstrainedInternetAccess differ.
