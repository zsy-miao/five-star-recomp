// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Mods;

/// <summary>
/// <c>--fixed-frame-clock</c>, a test tool: the title's frame clock advances by exactly 1/30 s per game frame, whatever
/// the frame took, so the camera and a cutscene's characters within a shot show the same moment in every boot at any
/// frame rate (shot starts, audio and ambient traffic do not follow it: docs/debugging.md). The clock update
/// (+0x22264d0) reads QueryPerformanceCounter twice a frame through rdi: the frame's delta is the first read minus the
/// stamp the second read left a frame earlier, and the timers it hands that to (+0x2226040) update through +0x2212d90,
/// which reads the counter once more for its own delta. Both read a virtual count instead: it starts at the real count
/// when the patches are made, the first of the frame's two reads adds frequency / 30 to it and the second reads it as it
/// is, so every frame's delta is one step; the timers' read sees the same count. Every other reader of the counter
/// (audio, streaming, the hang watchdog, the loader) keeps real time, so they drift against the game by the difference,
/// which is logged. Build 1.0.2.1 only (SHA-256 checked); every site's bytes are compared before anything is written.
/// </summary>
internal static unsafe class FixedFrameClock
{
    /// <summary>The steps a second: the title's 30 fps frame.</summary>
    public const int FramesPerSecond = 30;

    /// <summary>The drift is logged once per this many frames.</summary>
    public const long LoggedFrames = 1000;

    /// <summary>
    /// +0x22266a1: <c>mov rdi, [QueryPerformanceCounter]; lea rsi, [rsp+30h]; vmovss [time scale], xmm8; mov rcx, rsi;
    /// call rdi; mov rax, [rsi]</c>: the load of the counter's address becomes the virtual counter's.
    /// </summary>
    private const string FrameSite = "48 8B 3D A8 CE 56 04 48 8D 74 24 28 C5 7A 11 05 CB F4 BC 04 48 89 F1 FF D7 48 8B 06";
    private const int FrameReturn = 7;

    /// <summary>+0x2212dac: <c>mov rcx, rdi; call [QueryPerformanceCounter]; mov rax, [rdi]; mov rcx, [rsi+50h]</c>: the call reads the count.</summary>
    private const string TimerSite = "48 89 F9 FF 15 9B 07 58 04 48 8B 07 48 8B 4E 50";
    private const int TimerOffset = 3;
    private const int TimerReturn = 9;

    /// <summary>The state block: the virtual count, the step, whose turn it is (0 adds the step), the frames stepped.</summary>
    private const int CountOffset = 0;
    private const int StepOffset = 8;
    private const int FramesOffset = 24;
    private const int StateBytes = 32;

    // mov rax, imm64 (the state follows).
    private static readonly byte[] MovRax = [0x48, 0xB8];

    // mov rdi, imm64 (the virtual counter follows).
    private static readonly byte[] MovRdi = [0x48, 0xBF];

    // call rax.
    private static readonly byte[] CallRax = [0xFF, 0xD0];

    // rax is the state, rcx the LARGE_INTEGER*. On the frame's first read: count += step, frames += 1, turn = 1; on the
    // second: turn = 0. Then *rcx = count; eax = TRUE.
    private static readonly byte[] StepOrRead =
    [
        0x80, 0x78, 0x10, 0x00,                         // cmp byte [rax+10h], 0
        0x75, 0x11,                                     // jne second
        0x48, 0x8B, 0x50, 0x08,                         // mov rdx, [rax+8]
        0x48, 0x01, 0x10,                               // add [rax], rdx
        0x48, 0xFF, 0x40, 0x18,                         // inc qword [rax+18h]
        0xC6, 0x40, 0x10, 0x01,                         // mov byte [rax+10h], 1
        0xEB, 0x04,                                     // jmp store
        0xC6, 0x40, 0x10, 0x00,                         // second: mov byte [rax+10h], 0
    ];

    private static readonly byte[] StoreCount =
    [
        0x48, 0x8B, 0x10,                               // store: mov rdx, [rax]
        0x48, 0x89, 0x11,                               // mov [rcx], rdx
        0xB8, 0x01, 0x00, 0x00, 0x00,                   // mov eax, 1
        0xC3,                                           // ret
    ];

    private static byte* _state;
    private static long _loggedThousands;
    private static LoaderLog? _log;

    /// <summary>Whether the patches were made this run.</summary>
    public static bool Active => _state != null;

    /// <summary>Frames the clock stepped.</summary>
    public static long Frames
    {
        get
        {
            if (_state == null)
            {
                return 0;
            }

            return Volatile.Read(ref *(long*)(_state + FramesOffset));
        }
    }

    /// <summary>The virtual count less the real one, in seconds: how far the game's clock runs behind (negative) real time.</summary>
    public static double Drift
    {
        get
        {
            if (_state == null)
            {
                return 0;
            }

            return (double)(Volatile.Read(ref *(long*)(_state + CountOffset)) - Stopwatch.GetTimestamp()) / Stopwatch.Frequency;
        }
    }

    /// <summary>"; fixed frame clock: ..." for the sample line, logging the drift once per <see cref="LoggedFrames"/>; empty when off.</summary>
    public static string Summary
    {
        get
        {
            if (_state == null)
            {
                return string.Empty;
            }

            long frames = Frames;
            string text = $"; fixed frame clock: {frames} frames of 1/{FramesPerSecond} s, game clock minus real time {Drift:F1} s";

            if (frames / LoggedFrames > Interlocked.Read(ref _loggedThousands))
            {
                Interlocked.Exchange(ref _loggedThousands, frames / LoggedFrames);
                _log?.Info($"  [patch] --fixed-frame-clock: {frames} frames stepped, game clock minus real time {Drift:F2} s");
            }

            return text;
        }
    }

    /// <summary>The virtual counter's code (one function: the frame's step-or-read; the timers' read is its tail) and the two patches that call it.</summary>
    public static IReadOnlyList<CodePatch> Create(LoaderLog log)
    {
        _log = log;
        _state = (byte*)NativeMemory.AllocZeroed(StateBytes);
        long step = Stopwatch.Frequency / FramesPerSecond;
        *(long*)(_state + CountOffset) = Stopwatch.GetTimestamp();
        *(long*)(_state + StepOffset) = step;

        byte[] stepCode = StepOrReadCode((nint)_state);
        byte[] readCode = ReadCode((nint)_state);
        nint code = Executable([.. stepCode, .. readCode]);
        log.Info($"  [patch] --fixed-frame-clock: the title's frame clock steps {step} of {Stopwatch.Frequency} counts (1/{FramesPerSecond} s) per game frame from the first frame on; audio, streaming and the loader keep real time (a test tool)");

        return
        [
            new(
                "fixed-frame-clock", OutputSizePatches.Module, OutputSizePatches.Sha256, true, "the frame clock reads a counter that steps 1/30 s a frame",
                BytePattern.Parse(FrameSite), 1, 0, null, null, "--fixed-frame-clock", FrameStub(code), FrameReturn),
            new(
                "fixed-frame-clock-timers", OutputSizePatches.Module, OutputSizePatches.Sha256, true, "the timers' own delta reads the same counter",
                BytePattern.Parse(TimerSite), 1, TimerOffset, null, null, "--fixed-frame-clock", TimerStub(code + stepCode.Length), TimerReturn),
        ];
    }

    /// <summary>The frame site's stub: rdi holds the virtual counter where it held the system's.</summary>
    internal static byte[] FrameStub(nint counter)
    {
        return [.. MovRdi, .. BitConverter.GetBytes((ulong)counter)];
    }

    /// <summary>The timer site's stub: the read is called where the system's counter was.</summary>
    internal static byte[] TimerStub(nint read)
    {
        return [.. MovRax, .. BitConverter.GetBytes((ulong)read), .. CallRax];
    }

    /// <summary>The frame's step-or-read: the state's address, the turn's step, the count stored.</summary>
    internal static byte[] StepOrReadCode(nint state)
    {
        return [.. MovRax, .. BitConverter.GetBytes((ulong)state), .. StepOrRead, .. StoreCount];
    }

    /// <summary>A read of the count as it is.</summary>
    internal static byte[] ReadCode(nint state)
    {
        return [.. MovRax, .. BitConverter.GetBytes((ulong)state), .. StoreCount];
    }

    /// <summary><paramref name="code"/> in a page of its own, read-execute; called through a register, so anywhere.</summary>
    internal static nint Executable(byte[] code)
    {
        nint page = Kernel32.VirtualAlloc(0, Win32Constants.PageSize, Win32Constants.MemReserveCommit, Win32Constants.PageReadWrite);

        if (page == 0)
        {
            throw new InvalidOperationException("--fixed-frame-clock: no page for the virtual counter");
        }

        code.CopyTo(new Span<byte>((void*)page, code.Length));
        uint previous;
        _ = Kernel32.VirtualProtect(page, Win32Constants.PageSize, Win32Constants.PageExecuteRead, &previous);
        _ = Kernel32.FlushInstructionCache(Kernel32.GetCurrentProcess(), page, Win32Constants.PageSize);

        return page;
    }
}
