// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Formats.Memory;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims;

namespace FiveStar.Loader.Memory;

/// <summary>
/// Samples the CPU's reads and writes of XMem pages, which write watch cannot follow (they are section views): every
/// scan, one page in <see cref="Stride"/> of those mapped gets PAGE_GUARD at its game address, and the previous sample
/// loses it. A guard is one-shot per 4 KiB page: the first access raises STATUS_GUARD_PAGE_VIOLATION, the kernel drops
/// the guard, and <see cref="EntryCode"/> (the first bytes of the fault reporter's handler, before any managed code,
/// as the access may be our own C#) notes the address, read or write and Rip in a ring and continues the thread. The
/// GPU reaches the same pages through the store's whole-section views, which are never guarded, and DirectStorage
/// writes through them too. A kernel access to a guarded page (a ReadFile into it) fails once instead of faulting.
/// </summary>
internal sealed unsafe class CensusGuards
{
    /// <summary>Entries the ring holds (a power of two); hits past it between two drains are lost and counted.</summary>
    private const int RingEntries = 4096;

    private const int EntryBytes = 32;
    private const int HeaderBytes = 64;
    private const int LowOffset = 8;
    private const int HighOffset = 16;
    private const int RipOffset = 16;

    /// <summary>Where the jb's displacement byte lies, counted back from the end of <see cref="InRange"/>.</summary>
    private const int BelowJumpFromEnd = 7;

    /// <summary>winnt.h PAGE_GUARD, PAGE_READONLY, PAGE_READWRITE; EXCEPTION_RECORD ExceptionInformation[0] of a write.</summary>
    private const uint PageGuard = 0x100;
    private const ulong WriteAccess = 1;

    /// <summary>The default share of mapped pages guarded at a time: one in 64.</summary>
    public const int DefaultStride = 64;

    // rcx is EXCEPTION_POINTERS. A guard-page violation inside [low, high) of the ring's header is noted and continued.
    private static readonly byte[] IsGuardHit =
    [
        0x48, 0x8B, 0x01,                               // mov rax,[rcx]
        0x81, 0x38, 0x01, 0x00, 0x00, 0x80,             // cmp dword ptr [rax],80000001h
        0x75, 0x00,                                     // jne past
    ];

    /// <summary><c>mov r8,imm64</c>: the ring's address follows.</summary>
    private static readonly byte[] MovR8 = [0x49, 0xB8];

    private static readonly byte[] InRange =
    [
        0x4C, 0x8B, 0x48, 0x28,                         // mov r9,[rax+28h] (ExceptionInformation[1], the address)
        0x4D, 0x3B, 0x48, 0x08,                         // cmp r9,[r8+8]
        0x72, 0x00,                                     // jb past
        0x4D, 0x3B, 0x48, 0x10,                         // cmp r9,[r8+10h]
        0x73, 0x00,                                     // jae past
    ];

    private static readonly byte[] NoteAndContinue =
    [
        0x41, 0xBA, 0x01, 0x00, 0x00, 0x00,             // mov r10d,1
        0xF0, 0x45, 0x0F, 0xC1, 0x10,                   // lock xadd [r8],r10d
        0x41, 0x81, 0xE2, 0xFF, 0x0F, 0x00, 0x00,       // and r10d,0FFFh
        0x49, 0xC1, 0xE2, 0x05,                         // shl r10,5
        0x4F, 0x8D, 0x44, 0x10, 0x40,                   // lea r8,[r8+r10+40h]
        0x4D, 0x89, 0x08,                               // mov [r8],r9 (address)
        0x4C, 0x8B, 0x48, 0x20,                         // mov r9,[rax+20h] (ExceptionInformation[0], read 0 or write 1)
        0x4D, 0x89, 0x48, 0x08,                         // mov [r8+8],r9
        0x48, 0x8B, 0x51, 0x08,                         // mov rdx,[rcx+8] (CONTEXT)
        0x4C, 0x8B, 0x8A, 0xF8, 0x00, 0x00, 0x00,       // mov r9,[rdx+0F8h] (Rip)
        0x4D, 0x89, 0x48, 0x10,                         // mov [r8+10h],r9
        0x65, 0x4C, 0x8B, 0x0C, 0x25, 0x48, 0x00, 0x00, 0x00,   // mov r9,gs:[48h] (thread id)
        0x4D, 0x89, 0x48, 0x18,                         // mov [r8+18h],r9
        0xB8, 0xFF, 0xFF, 0xFF, 0xFF,                   // mov eax,-1 (EXCEPTION_CONTINUE_EXECUTION)
        0xC3,                                           // ret
    ];

    private static readonly byte* Ring = (byte*)NativeMemory.AllocZeroed(HeaderBytes + ((nuint)RingEntries * EntryBytes));

    private readonly List<(nint Page, uint Protection)> _armed = [];
    private readonly object _drainGate = new();
    private uint _seen;
    private long _lost;
    private long _hits;
    private long _refused;
    private long _scans;

    /// <summary>
    /// Whether the census guards pages, or without it the plain-page guards do (<see cref="Shims.XMemPlainPages.Guarded"/>):
    /// <see cref="EntryCode"/> is emitted only then (set before the fault reporter installs).
    /// </summary>
    public static bool Enabled { get; set; }

    /// <summary>One mapped page in this many is guarded per scan.</summary>
    public static int Stride { get; set; } = DefaultStride;

    /// <summary>Hits counted so far (each a fault the thread took: the guards' cost on the game's side).</summary>
    public long Hits => Interlocked.Read(ref _hits);

    /// <summary>Hits lost to a full ring.</summary>
    public long Lost => Interlocked.Read(ref _lost);

    /// <summary>Guards VirtualProtect refused.</summary>
    public long Refused => Interlocked.Read(ref _refused);

    /// <summary>Called (game instruction address, address read) for each read the game's code took a guard hit on.</summary>
    public Action<ulong, ulong>? GameRead { get; set; }

    /// <summary>The ring's start, for a test of <see cref="EntryCode"/>: its count, low, high, then at + 64 entries of 32 bytes.</summary>
    public static byte* RingStart => Ring;

    /// <summary>
    /// The handler's first instructions when <see cref="Enabled"/>, else none: a STATUS_GUARD_PAGE_VIOLATION at an
    /// address inside the ring's [low, high) appends {address, access, Rip, thread id} to the ring and returns
    /// EXCEPTION_CONTINUE_EXECUTION; anything else falls through to the code that follows, rcx unchanged.
    /// </summary>
    public static byte[] EntryCode()
    {
        if (!Enabled)
        {
            return [];
        }

        var code = new List<byte>(IsGuardHit);
        int notGuard = code.Count - 1;
        code.AddRange(MovR8);
        code.AddRange(BitConverter.GetBytes((ulong)Ring));

        code.AddRange(InRange);
        int below = code.Count - BelowJumpFromEnd;
        int above = code.Count - 1;
        code.AddRange(NoteAndContinue);

        foreach (int jump in new[] { notGuard, below, above })
        {
            code[jump] = (byte)(code.Count - (jump + 1));
        }

        return [.. code];
    }

    /// <summary>Sets the range guard hits are taken in: every XMem reservation lies inside it.</summary>
    public static void SetRange(ulong low, ulong high)
    {
        *(ulong*)(Ring + LowOffset) = low;
        *(ulong*)(Ring + HighOffset) = high;
    }

    /// <summary>
    /// Takes the guards of the last scan off, guards the next share of mapped pages and counts each (<see cref="CensusCounter.Armed"/>).
    /// </summary>
    public void Scan(XMemPhysicalMemory memory, CensusBlocks blocks)
    {
        Disarm();
        long scan = _scans++;
        int stride = Math.Max(1, Stride);

        memory.VisitMappedPages((page, readOnly) =>
        {
            if (!Sampled(page, scan, stride))
            {
                return;
            }

            uint protection = readOnly ? Win32Constants.PageReadOnly : Win32Constants.PageReadWrite;
            uint old;

            if (Kernel32.VirtualProtect(page, (nuint)XMemPhysicalMemory.PageSize, protection | PageGuard, &old) == 0)
            {
                _refused++;

                return;
            }

            _armed.Add((page, protection));
            blocks.Bump((ulong)page, CensusCounter.Armed);
        });
    }

    /// <summary>
    /// Whether <paramref name="page"/> is guarded in scan <paramref name="scan"/>: by its address, so every page is
    /// guarded once in <paramref name="stride"/> scans in a row whatever else is mapped. Its place among the mapped
    /// pages, used before, moves whenever the game maps or unmaps a page below it.
    /// </summary>
    public static bool Sampled(nint page, long scan, int stride)
    {
        return (((ulong)page / XMemPhysicalMemory.PageSize) + (ulong)scan) % (ulong)stride == 0;
    }

    /// <summary>Counts the hits since the last drain: the game's reads and writes, and the loader's own accesses apart.</summary>
    public void Drain(CensusBlocks blocks, Func<ulong, bool> isGame)
    {
        lock (_drainGate)
        {
            DrainRing(blocks, isGame);
        }
    }

    /// <summary>
    /// Hands each hit the ring took since <paramref name="seen"/> to <paramref name="hit"/> (address, write, Rip) and
    /// moves <paramref name="seen"/> on; returns the hits taken, of which <paramref name="lost"/> fell off a full ring.
    /// One reader: the census, or without it the plain-page guards (<see cref="Shims.XMemPlainPages"/>).
    /// </summary>
    public static uint ReadRing(ref uint seen, out uint lost, Action<ulong, bool, ulong> hit)
    {
        uint written = Volatile.Read(ref *(uint*)Ring);
        uint count = written - seen;
        lost = 0;

        if (count > RingEntries)
        {
            lost = count - RingEntries;
            seen = written - RingEntries;
        }

        for (; seen != written; seen++)
        {
            byte* entry = Ring + HeaderBytes + ((seen % RingEntries) * EntryBytes);
            ulong address = *(ulong*)entry;
            bool write = *(ulong*)(entry + sizeof(ulong)) == WriteAccess;

            hit(address, write, *(ulong*)(entry + RipOffset));
        }

        return count;
    }

    private void DrainRing(CensusBlocks blocks, Func<ulong, bool> isGame)
    {
        _hits += ReadRing(ref _seen, out uint lost, (address, write, rip) =>
        {
            if (!isGame(rip))
            {
                blocks.Bump(address, CensusCounter.LoaderAccess);
            }
            else if (write)
            {
                blocks.Bump(address, CensusCounter.CpuWrite);
            }
            else
            {
                blocks.Bump(address, CensusCounter.CpuRead);
                GameRead?.Invoke(rip, address);
            }
        });

        _lost += lost;
    }

    /// <summary>Takes every guard of the last scan off (a page the game remapped since gets its view's protection again).</summary>
    public void Disarm()
    {
        foreach (var (page, protection) in _armed)
        {
            uint old;
            _ = Kernel32.VirtualProtect(page, (nuint)XMemPhysicalMemory.PageSize, protection, &old);
        }

        _armed.Clear();
    }
}
