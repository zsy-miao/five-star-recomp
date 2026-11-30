# Input

The loader answers the console's GameInput API with a virtual gamepad fed by the keyboard and mouse, and can play a
script of timed presses that waits for screens it has learned. Read this to map keys, to write an input script for a
boot, or to change the GameInput shim (`src/FiveStar.Loader/Shims/Input`).

## GameInput

`gameinput.dll` is declared Xbox-only, so the PC GameInput.dll is never loaded; API-set names matching
`*-ms-win-*gameinput*` answer for symbols starting with `GameInput`. The layouts follow GameInput.h of the PC GDK
251005 (API v0) and live in one file, `Shims/Input/GameInputLayout.cs`.

| Interface | Implemented | Behaviour |
|---|---|---|
| IGameInput | QueryInterface, AddRef, Release, GetCurrentTimestamp, GetCurrentReading, GetNextReading, GetPreviousReading, RegisterDeviceCallback, StopCallback, UnregisterCallback, FindDeviceFromId | timestamps in microseconds; readings filtered by kind (any bit in common, 0 matches all) and device; no match: `GAMEINPUT_E_READING_NOT_FOUND`; FindDeviceFromId finds connected devices only, else `GAMEINPUT_E_DEVICE_NOT_FOUND` |
| IGameInputReading | QueryInterface, AddRef, Release, GetInputKind, GetSequenceNumber, GetTimestamp, GetDevice, GetRawReport (false), GetKeyCount, GetKeyState, GetMouseState, GetGamepadState | the state is copied out of the reading object |
| IGameInputDevice | QueryInterface, AddRef, Release, GetDeviceInfo, GetDeviceStatus, GetBatteryState (unknown), SetRumbleState (low and high motors) | |

Every other slot logs its first call and returns E_NOTIMPL, or 0 for a method that does not return an HRESULT.

The executable uses the v0 layout: `GameInputCreate(IGameInput**)` through one cached getter, IGameInput slots 4
(GetCurrentReading), 5 (GetNextReading), 6 (GetPreviousReading), 9 (RegisterDeviceCallback with blocking enumeration),
13 (UnregisterCallback with a timeout) and 16 (FindDeviceFromId); reading slots 14, 15 (keys) and 22 (gamepad);
device slot 3, from whose info it copies the id at +0x20. It asks only for the Gamepad (0x40000) and Keyboard (0x10)
kinds, never Mouse, so the mouse reaches it through the keyboard-and-mouse gamepad.

**Gamepad to user.** The game pairs pads and users itself; it calls no XUser device-association API. Its user manager
(0x149ab3020) registers the Gamepad callback (0x142211cc0) and keeps four user slots (+0x28, 0xA0 each) with their
committed copies (+0x2A8). A gamepad that connects while a slot has a user and no pad goes to that slot; otherwise it
waits in an unassigned list (+0x560). The manager's per-frame update (vtable +0x18, from the platform task
0x1405389e0) polls the unassigned pads (GetCurrentReading, then GetPreviousReading) and pairs the first one whose
buttons change to none (a press and release), then copies changed slots to the committed set and notifies listeners.
The profile listener then binds the pad (0x143db1140) and the per-pad update (0x140e79510) posts the sign-in message
(type 2) that fills the active-player record (0x1498489c8). With no user yet at boot, the callback parks the pad, so
pairing needs that per-frame update and a press.

**Account selection.** A run can stop at the title's account selection (`Y  Player  A`) while a script only presses A:
reported twice on a tester's machine, where a Y press about 25 s in let it go on. Here an empty save folder with
[first-run.input](first-run.input) (A only) reaches the story load on the same build, as earlier builds did, and no
input code changed in between, so a script that may meet the screen adds a `PadY` press (for example `25 PadY hold
0.3`); Y picks the offline user `Player`.

QueryInterface answers IUnknown and the object's own interface id; any other id gets E_NOINTERFACE, logged once.

| Device | Source | Kind |
|---|---|---|
| XInput gamepad 1..4 | `xinput1_4.dll`; sticks -1..1, triggers 0..1, no dead zone; an empty slot is probed once a second | Gamepad, family XboxOne |
| Keyboard | `GetAsyncKeyState`; up to 16 keys per reading, scan code from `MapVirtualKeyW`, code point 0 | Keyboard |
| Mouse | `GetCursorPos` deltas accumulated into the position; buttons from `GetAsyncKeyState`; no wheel | Mouse |
| Keyboard and mouse gamepad | the mapping below | Gamepad, family Virtual |

The sources are polled on the game's own calls, at most once per millisecond and by one thread at a time; a reading
is added only when a device's state changes. The last 256 readings are kept; a reading the game holds is never
reused. The keyboard and mouse sources need no window and read the whole desktop whether or not the game has focus;
mouse motion stops at the screen edges. `RegisterDeviceCallback` reports connected devices on the calling thread
before it returns (for asynchronous and blocking enumeration alike); later connects and disconnects are reported on
the thread whose call polled them. Releasing IGameInput or a device to 0 keeps the object for the process.

**Keyboard-and-mouse gamepad.** `--input <file>` replaces settings of the default mapping, one per line, `#` starting
a comment:

```
virtual-gamepad    on                # on | off at start
toggle             ScrollLock        # key that connects and disconnects it; none for no key
left-stick         W A S D           # up left down right; diagonals on the unit circle
mouse-sensitivity  1.0               # right-stick deflection per 1000 px/s of mouse motion
mouse-curve        1.0               # exponent after clamping to the unit circle
left-trigger       MouseRight
right-trigger      MouseLeft
b C
x R
y F
left-shoulder Q
right-shoulder E
left-thumb LeftShift
right-thumb V
```

These are the defaults. `a`, `menu`, `view` and `dpad-up`, `dpad-down`, `dpad-left`, `dpad-right` have no key until a
line gives them one (`a Space`, `dpad-down Down`); the first-run screens want A and the d-pad
([running.md](running.md#first-run-in-the-game)). Keys are letters, digits, `F1`..`F24`, `Space`, `Tab`, `Enter`, `Escape`, `Backspace`,
`CapsLock`, `ScrollLock`, `Insert`, `Delete`, `Home`, `End`, `PageUp`, `PageDown`, the arrows `Up` `Down` `Left`
`Right`, `LeftShift` `RightShift` `LeftCtrl` `RightCtrl` `LeftAlt` `RightAlt`, `MouseLeft` `MouseRight` `MouseMiddle`
`Mouse4` `Mouse5`, a virtual-key code as `0x..`, or `none`. The right stick follows mouse speed: deflection =
sensitivity Ã— speed / 1000 px/s, clamped to 1, then raised to the curve exponent; screen down is stick down.


## Input script

**Input script.** `--input-script` lines are `<seconds> <key> [hold <s>] [repeat <n> every <s>]`, times from loader
start or from the start of their screen block (below; `+<s>`: that long after the previous line), keys named as in the input config, `#` a comment. A scripted key counts as held on the desktop, so the keyboard
and the keyboard-and-mouse gamepad's bindings never see it (the game read a key bound to both twice: a check box ticked on and off). `PadA`, `PadB`, `PadX`, `PadY`, `PadMenu`, `PadView` and the d-pad's `PadUp`, `PadDown`, `PadLeft`, `PadRight`
press that gamepad button alone; `PadLUp`, `PadLDown`, `PadLLeft`, `PadLRight` push the left stick to that edge. Script only, the cursor is parked once in the top right corner, off the menus. The game reads input only through its own GameInput
calls; a press while it does not poll has no effect. `<seconds> capture` reads back the next present at that time
(with `--capture-dir`, [diagnostics](d3d12x-diagnostics.md#readback-aids)); `<seconds> dump` makes the next present the
`--dump-frame` frame (with the draw trace; `--dump-frame-dir`, `-filter`, `-max` and `-min-width` apply); `<seconds> exit`
ends the run as `--exit-after-present` does once every `capture` and `dump` line started before it is written (one
that never is is given up 600 presents later, named). In a screen block they act at the screen, whatever the present
count: `screen move-around`, `2 capture`, `3 dump`, `5 exit`. `<seconds> cursor <dx> <dy> [hold <s>] [repeat â€¦]`
moves the cursor dx, dy pixels a second for the hold time, which the keyboard-and-mouse gamepad turns into the right
stick (full at 1000). [first-run.input](first-run.input) answers the first-run screens. The loader follows the file while the game
runs: every 250 ms it reloads it when its write time changed, so lines appended with later times drive the game
interactively (the log names each reload with the loader time; captures already due at a reload are skipped). The
real keyboard and mouse are left out while a script runs unless `--allow-real-input` is given or F9 hands them back.

**Screen blocks.** A line `screen <name>` starts a block whose times count from the moment the screen `<name>` shows,
not from loader start; the lines before the first one are block 0. Blocks begin in order: while a block waits, the
loader reads back the presented frame about four times a second and shrinks it to a signature, 48 x 27 cells of mean
luminance. The frame shows the screen when at most 40 cells differ by more than 16 levels from the learned
signature (a moved focus or a small animation changes a few cells, another screen hundreds), two reads in a row. When
a block begins, the presses of the blocks before it that have not started are dropped, so `0 Space repeat 400 every 3`
taps only until the next screen shows. The log names each screen with its time and, every 10 s while a block waits,
the nearest frame seen. Screens are learned from the user's own frames, into `--screens`: one line
`<name> <signature> [<max changed cells>]` each. `<seconds> learn <name>` learns the next frame as `<name>`; while a
block waits for a screen it does not know, pressing F8 (the real key) when it shows learns it and begins the block.
Without a boot, `fivestar screen learn <present-N.png> <name> --screens <file> [--limit <cells>]` learns a captured
present (`--capture-dir`), and `fivestar screen match <png> <name> --screens <file> [--region <c0,r0,c1,r1>]` counts
how many cells of another capture differ from it. A `capture` also logs the frame's signature. Nothing is read back while no block waits.

**Change blocks, regions and timeouts.** A line `change <name> [<min changed cells>]` starts a block that needs no
learned screen: it begins once at least that many cells (default 1) differ, two reads in a row, from the last frame
before the block before it pressed its first key. So a step is a press repeated in one block (`1 Space repeat 18 every
2.5`) and a `change` block after it: a dropped press is pressed again, and the repeats stop once one took (pressing a
check box twice would clear it). `screen` and `change` lines take `region <first column> <first row> <last column>
<last row>` (cells, 0-47 and 0-26) to compare only that part of the frame, away from text that scrolls by itself, and
`timeout <s>`: that long after the block before began, the block begins anyway and the log warns. `settle <s>` (with
`settle-region <c0> <r0> <c1> <r1>`, default the whole frame) holds a block whose screen or change showed until that
region has stayed still (at most 1 cell changed between reads) for that long, so a first press does not land on a
screen still fading in.
The loader is built with `<CETCompat>false</CETCompat>`: with CET shadow stacks, SEH resuming inside mapped code
fail-fasts (0x30).
