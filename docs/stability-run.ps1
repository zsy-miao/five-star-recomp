# Copyright (c) 2026 Five Star Recomp contributors.
# SPDX-License-Identifier: GPL-3.0-or-later
#
# The stability regression run (docs/debugging.md#regression-run): boots the game from a copy of a prologue save with
# stability-run.input, which captures 40 presents in a row in the opening cutscene and 40 at the Move around prompt,
# then asks `fivestar stability` for the verdict. Exit code 0: every hard row of the stability report is 0, the prompt
# is still frame to frame and, with a baseline, the cutscene run matches the baseline's.
#
#   -Game        the game's executable
#   -Saves       a save folder that stands at the start of the prologue; it is copied, never written
#   -Out         a new folder for this run: its log, its save copy and its captures (captures\)
#   -Baseline    the captures folder of an accepted run; without one the cutscene run is not compared
#   -Screens     the learned screens (start-screen, move-around); default: the loader's own file
#   -Arguments   more loader options: the caches and folders of your setup (--work-dir, --shader-dir, ...)
#   -Allow       invariants whose hard rows do not fail (I5,I6): known faults that are not fixed yet
#   -Accept      after a passing run, copy its captures to -Baseline (which must not exist yet)
param(
    [Parameter(Mandatory = $true)][string]$Game,
    [Parameter(Mandatory = $true)][string]$Saves,
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$Baseline,
    [string]$Screens,
    [string[]]$Arguments = @(),
    [string]$Allow,
    [string]$Loader = (Join-Path $PSScriptRoot '..\artifacts\bin\FiveStar.Loader\release_win-x64\fivestar-loader.exe'),
    [string]$Cli = (Join-Path $PSScriptRoot '..\artifacts\bin\FiveStar.Cli\release\fivestar.exe'),
    [int]$RunLength = 40,
    [int]$LastPresent = 2600,
    [int]$TimeoutSeconds = 600,
    [switch]$Accept
)

$ErrorActionPreference = 'Stop'

# The loader's exit codes for a boot that ended as asked: on request (3), and with a hard row above 0 (4).
$endedOnRequest = 3
$unstable = 4

if (Test-Path $Out) { throw "$Out exists: every run gets a new folder" }
if ($Accept -and -not $Baseline) { throw '-Accept needs -Baseline' }
if ($Accept -and (Test-Path $Baseline)) { throw "$Baseline exists: remove the old baseline first" }

New-Item -ItemType Directory -Path $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$captures = Join-Path $Out 'captures'
$saveCopy = Join-Path $Out 'saves'
Copy-Item -Recurse -Path $Saves -Destination $saveCopy

$boot = @(
    '--load', $Game, '--no-exports', '--run', '--run-timeout', $TimeoutSeconds,
    '--save-dir', $saveCopy, '--log', (Join-Path $Out 'boot.log'),
    '--input-script', (Join-Path $PSScriptRoot 'stability-run.input'),
    '--capture-dir', $captures, '--script-capture-run', $RunLength,
    '--exit-when-done', '--exit-after-present', $LastPresent,
    '--sample-threads', 30, '--output', '1920x1080', '--stability-gate')

if ($Screens) { $boot += @('--screens', $Screens) }

& $Loader @boot @Arguments | Out-Null
$code = $LASTEXITCODE
Write-Output "boot: exit code $code, log $(Join-Path $Out 'boot.log')"

if ($code -ne $endedOnRequest -and $code -ne $unstable) {
    Write-Output '=> FAIL: the boot did not end as asked'
    exit 1
}

# Run 1 is the cutscene: its scene moves, so it is compared with the baseline's run or not at all.
$gate = @('stability', $captures, '--mask', (Join-Path $PSScriptRoot 'stability-run.mask'), '--moving', '1')

if ($Baseline -and -not $Accept) { $gate += @('--baseline', $Baseline) }
if ($Allow) { $gate += @('--allow', $Allow) }

& $Cli @gate
$verdict = $LASTEXITCODE

if ($verdict -eq 0 -and $Accept) {
    Copy-Item -Recurse -Path $captures -Destination $Baseline
    Write-Output "baseline: $Baseline"
}

exit $verdict
