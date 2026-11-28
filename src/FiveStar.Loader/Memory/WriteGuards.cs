// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Memory;

/// <summary>
/// Write guards on 64 KiB pages of the game's views of XMem frames (<c>--texture-convert-once</c>): an armed page is
/// read-only at its game address and has its bit set in a bitmap over [low, low + span). A CPU write there raises an
/// access violation; <see cref="EntryCode"/>, the first bytes of the fault reporter's handler (before any managed code,
/// as the writer may be our own C#), clears the bit, notes the page and Rip in a ring, makes the page read-write again
/// with VirtualProtect and continues the thread, so the write goes on and is seen once per arming. Reads cost nothing.
/// A page is armed before its bytes are read (<see cref="Arm"/>), so a write after the read always faults; one before
/// it is in the bytes read. The GPU and DirectStorage use the store's whole-section views, which are never guarded.
/// Measured on an RTX 4090 machine: VirtualProtect works on such a second view while the store view is imported, and
/// the GPU is unaffected (docs/physical-memory.md). A kernel write into an armed page (a ReadFile into it) fails instead.
/// </summary>
internal static unsafe class WriteGuards
{
    /// <summary>Entries the ring holds (a power of two); hits past it between two drains are lost and counted.</summary>
    private const int RingEntries = 4096;

    private const int EntryBytes = 16;
    private const int HeaderBytes = 64;
    private const int LowOffset = 8;
    private const int SpanOffset = 16;
    private const int BitmapOffset = 24;
    private const int PageShift = 16;
    private const int BitsPerWord = 64;
    private const ulong PageBytes = 0x10000;

    /// <summary>winnt.h PAGE_READONLY, PAGE_READWRITE.</summary>
    private const uint ReadOnly = 0x02;
    private const uint ReadWrite = 0x04;

    // rcx is EXCEPTION_POINTERS. Jumps to the end are rel32 (0F 8x), their displacements set by EntryCode.
    private static readonly byte[] IsWriteFault =
    [
        0x48, 0x8B, 0x01,                               // mov rax,[rcx]
        0x81, 0x38, 0x05, 0x00, 0x00, 0xC0,             // cmp dword ptr [rax],0C0000005h
        0x0F, 0x85, 0, 0, 0, 0,                         // jne past
        0x48, 0x83, 0x78, 0x20, 0x01,                   // cmp qword ptr [rax+20h],1 (ExceptionInformation[0]: a write)
        0x0F, 0x85, 0, 0, 0, 0,                         // jne past
    ];

    /// <summary>Where the rel32 jumps lie in <see cref="IsWriteFault"/> and <see cref="IsArmed"/>, all to the end of the code.</summary>
    private static readonly int[] FaultJumps = [9, 20];
    private static readonly int[] ArmedJumps = [8, 18, 37];

    /// <summary>A rel32 jump: two opcode bytes, then the displacement from its end.</summary>
    private const int JumpOpcodeBytes = 2;
    private const int JumpBytes = 6;

    /// <summary><c>mov r8,imm64</c>: the header's address follows.</summary>
    private static readonly byte[] MovR8 = [0x49, 0xB8];

    private static readonly byte[] IsArmed =
    [
        0x4C, 0x8B, 0x48, 0x28,                         // mov r9,[rax+28h] (ExceptionInformation[1], the address)
        0x4D, 0x2B, 0x48, 0x08,                         // sub r9,[r8+8] (low)
        0x0F, 0x82, 0, 0, 0, 0,                         // jb past
        0x4D, 0x3B, 0x48, 0x10,                         // cmp r9,[r8+10h] (span)
        0x0F, 0x83, 0, 0, 0, 0,                         // jae past
        0x49, 0xC1, 0xE9, 0x10,                         // shr r9,10h (page index)
        0x4D, 0x8B, 0x50, 0x18,                         // mov r10,[r8+18h] (bitmap)
        0xF0, 0x4D, 0x0F, 0xB3, 0x0A,                   // lock btr [r10],r9
        0x0F, 0x83, 0, 0, 0, 0,                         // jnc past (not armed: someone else's fault)
    ];

    private static readonly byte[] NoteAndUnprotect =
    [
        0x51,                                           // push rcx
        0x48, 0x83, 0xEC, 0x30,                         // sub rsp,30h
        0x4C, 0x8B, 0x58, 0x28,                         // mov r11,[rax+28h]
        0x41, 0xBA, 0x01, 0x00, 0x00, 0x00,             // mov r10d,1
        0xF0, 0x45, 0x0F, 0xC1, 0x10,                   // lock xadd [r8],r10d
        0x41, 0x81, 0xE2, 0xFF, 0x0F, 0x00, 0x00,       // and r10d,0FFFh
        0x49, 0xC1, 0xE2, 0x04,                         // shl r10,4
        0x4F, 0x8D, 0x54, 0x10, 0x40,                   // lea r10,[r8+r10+40h]
        0x4D, 0x89, 0x1A,                               // mov [r10],r11 (address)
        0x48, 0x8B, 0x51, 0x08,                         // mov rdx,[rcx+8] (CONTEXT)
        0x48, 0x8B, 0x92, 0xF8, 0x00, 0x00, 0x00,       // mov rdx,[rdx+0F8h] (Rip)
        0x49, 0x89, 0x52, 0x08,                         // mov [r10+8],rdx
        0x4C, 0x89, 0xD9,                               // mov rcx,r11
        0x48, 0x81, 0xE1, 0x00, 0x00, 0xFF, 0xFF,       // and rcx,-10000h
        0xBA, 0x00, 0x00, 0x01, 0x00,                   // mov edx,10000h
        0x41, 0xB8, 0x04, 0x00, 0x00, 0x00,             // mov r8d,4 (PAGE_READWRITE)
        0x4C, 0x8D, 0x4C, 0x24, 0x28,                   // lea r9,[rsp+28h] (old protection)
        0x48, 0xB8,                                     // mov rax,imm64 (VirtualProtect follows)
    ];

    private static readonly byte[] CallAndContinue =
    [
        0xFF, 0xD0,                                     // call rax
        0x48, 0x83, 0xC4, 0x30,                         // add rsp,30h
        0x59,                                           // pop rcx
        0xB8, 0xFF, 0xFF, 0xFF, 0xFF,                   // mov eax,-1 (EXCEPTION_CONTINUE_EXECUTION)
        0xC3,                                           // ret
    ];

    private static readonly byte* Header = (byte*)NativeMemory.AllocZeroed(HeaderBytes + ((nuint)RingEntries * EntryBytes));
    private static readonly object Gate = new();
    private static uint _seen;
    private static long _lost;
    private static long _hits;
    private static long _armed;
    private static long _refused;

    /// <summary>Whether pages are guarded: <see cref="EntryCode"/> is emitted only then (set before the fault reporter installs).</summary>
    public static bool Enabled { get; set; }

    /// <summary>Whether a range was set (<see cref="SetRange"/>).</summary>
    public static bool Ready => *(ulong*)(Header + SpanOffset) != 0;

    public static long Hits => Interlocked.Read(ref _hits);

    public static long Lost => Interlocked.Read(ref _lost);

    public static long Armed => Interlocked.Read(ref _armed);

    public static long Refused => Interlocked.Read(ref _refused);

    /// <summary>The header, for a test of <see cref="EntryCode"/>: count, low, span, bitmap, then at + 64 entries of 16 bytes.</summary>
    public static byte* HeaderStart => Header;

    /// <summary>
    /// The handler's first instructions when <see cref="Enabled"/>, else none: a write access violation at an armed page
    /// appends {address, Rip} to the ring, makes the page read-write and returns EXCEPTION_CONTINUE_EXECUTION; anything
    /// else falls through to the code that follows, rcx unchanged.
    /// </summary>
    public static byte[] EntryCode()
    {
        if (!Enabled)
        {
            return [];
        }

        var code = new List<byte>(IsWriteFault);
        code.AddRange(MovR8);
        code.AddRange(BitConverter.GetBytes((ulong)Header));
        int armed = code.Count;
        code.AddRange(IsArmed);

        code.AddRange(NoteAndUnprotect);
        code.AddRange(BitConverter.GetBytes((ulong)NativeLibrary.GetExport(NativeLibrary.Load("kernel32.dll"), "VirtualProtect")));
        code.AddRange(CallAndContinue);
        var jumps = FaultJumps.Concat(ArmedJumps.Select(at => armed + at));

        foreach (int at in jumps)
        {
            BitConverter.GetBytes(code.Count - (at + JumpBytes)).CopyTo(CollectionsMarshal.AsSpan(code)[(at + JumpOpcodeBytes)..]);
        }

        return [.. code];
    }

    /// <summary>The range guarded pages lie in (every XMem reservation): the bitmap is made for it once, before any page is armed.</summary>
    public static void SetRange(ulong low, ulong high)
    {
        lock (Gate)
        {
            if (Ready || high <= low)
            {
                return;
            }

            ulong pages = ((high - low) >> PageShift) + 1;
            nuint bytes = (nuint)((pages + BitsPerWord - 1) / BitsPerWord * sizeof(ulong));
            *(ulong*)(Header + BitmapOffset) = (ulong)NativeMemory.AllocZeroed(bytes);
            *(ulong*)(Header + LowOffset) = low;
            Volatile.Write(ref *(ulong*)(Header + SpanOffset), high - low);
        }
    }

    /// <summary>
    /// Arms the 64 KiB page at <paramref name="page"/> (a game address, mapped read-write): its bit first, then the
    /// read-only protection, so a write in between does not fault unarmed. False outside the range or when refused.
    /// </summary>
    public static bool Arm(nint page)
    {
        ulong low = *(ulong*)(Header + LowOffset);
        ulong offset = (ulong)page - low;

        if (!Ready || (ulong)page < low || offset >= *(ulong*)(Header + SpanOffset))
        {
            return false;
        }

        ulong index = offset >> PageShift;
        ulong* bitmap = *(ulong**)(Header + BitmapOffset);
        ulong bit = 1UL << (int)(index % BitsPerWord);
        Interlocked.Or(ref bitmap[index / BitsPerWord], bit);
        uint old;

        if (Kernel32.VirtualProtect((nint)((ulong)page & ~(PageBytes - 1)), (nuint)PageBytes, ReadOnly, &old) == 0)
        {
            Interlocked.And(ref bitmap[index / BitsPerWord], ~bit);
            Interlocked.Increment(ref _refused);

            return false;
        }

        Interlocked.Increment(ref _armed);

        return true;
    }

    /// <summary>
    /// Takes the guard off the page at <paramref name="page"/> before the kernel writes it (a file read into it): read-write
    /// first, then its bit, so a CPU write in between does not fault unarmed. False when it was not armed.
    /// </summary>
    public static bool Disarm(nint page)
    {
        ulong low = *(ulong*)(Header + LowOffset);
        ulong offset = (ulong)page - low;

        if (!Ready || (ulong)page < low || offset >= *(ulong*)(Header + SpanOffset))
        {
            return false;
        }

        ulong index = offset >> PageShift;
        ulong* bitmap = *(ulong**)(Header + BitmapOffset);
        ulong bit = 1UL << (int)(index % BitsPerWord);

        if ((Volatile.Read(ref bitmap[index / BitsPerWord]) & bit) == 0)
        {
            return false;
        }

        uint old;
        _ = Kernel32.VirtualProtect((nint)((ulong)page & ~(PageBytes - 1)), (nuint)PageBytes, ReadWrite, &old);
        Interlocked.And(ref bitmap[index / BitsPerWord], ~bit);

        return true;
    }

    /// <summary>
    /// Calls <paramref name="written"/> with each page a CPU write unprotected since the last drain (its game address)
    /// and whether the ring lost entries (then every guarded byte must be taken as written).
    /// </summary>
    public static void Drain(Action<nint> written, Action lost)
    {
        lock (Gate)
        {
            uint count = Volatile.Read(ref *(uint*)Header);
            uint fresh = count - _seen;
            _hits += fresh;

            if (fresh > RingEntries)
            {
                _lost += fresh - RingEntries;
                _seen = count - RingEntries;
                lost();
            }

            for (; _seen != count; _seen++)
            {
                byte* entry = Header + HeaderBytes + ((_seen % RingEntries) * EntryBytes);
                written((nint)(*(ulong*)entry & ~(PageBytes - 1)));
            }
        }
    }
}
