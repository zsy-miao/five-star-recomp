// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Memory;

/// <summary>
/// Write guards on 64 KiB pages of the game's views of XMem frames (<c>--texture-convert-once</c>). A guarded page has
/// its bit set in a native bitmap over [low, low + span), and while armed it is read-only at its game address (a second,
/// managed bitmap says which are). A CPU write there raises an access violation; <see cref="EntryCode"/>, the first
/// bytes of the fault reporter's handler (before any managed code, as the writer may be our own C#), makes any page of
/// the range it faults on read-write with VirtualProtect, notes the page and Rip in a ring and continues the thread, so
/// the write goes on. It does not ask the page's bit: a page left read-only without it (an arming that raced a disarm
/// of the same page, now serialized) passed the fault on, and the game died on a write into its own heap at 80 to 90 s
/// (w526, w580, w963, issue #64); a drain counts such a page (<see cref="Unguarded"/>) and reports it written. The bit
/// stays set: two threads writing one page at once both take the fault (w482 lost the game
/// when the first cleared it). A drain (<see cref="Drain"/>) clears the page's read-only mark; arming it again
/// (<see cref="Arm"/>) protects it again, and arming a page still read-only costs nothing, as every VirtualProtect
/// stalls every core for its TLB flush. Reads cost nothing. The GPU and DirectStorage use the store's whole-section
/// views, which are never guarded. Measured on an RTX 4090 machine: VirtualProtect works on such a second view while the
/// store view is imported, and the GPU is unaffected (docs/physical-memory.md).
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

    /// <summary>A rel32 jump: two opcode bytes, then the displacement from its end.</summary>
    private const int JumpOpcodeBytes = 2;
    private const int JumpBytes = 6;

    // rcx is EXCEPTION_POINTERS. Jumps to the end are rel32 (0F 8x), their displacements set by EntryCode.
    private static readonly byte[] IsWriteFault =
    [
        0x48, 0x8B, 0x01,                               // mov rax,[rcx]
        0x81, 0x38, 0x05, 0x00, 0x00, 0xC0,             // cmp dword ptr [rax],0C0000005h
        0x0F, 0x85, 0, 0, 0, 0,                         // jne past
        0x48, 0x83, 0x78, 0x20, 0x01,                   // cmp qword ptr [rax+20h],1 (ExceptionInformation[0]: a write)
        0x0F, 0x85, 0, 0, 0, 0,                         // jne past
    ];

    /// <summary>Where the rel32 jumps lie in <see cref="IsWriteFault"/>, <see cref="IsGuarded"/> and <see cref="CallAndContinue"/>.</summary>
    private static readonly int[] FaultJumps = [9, 20];
    private static readonly int[] GuardedJumps = [8, 18];
    private static readonly int[] CallJumps = [9];

    /// <summary><c>mov r8,imm64</c>: the header's address follows.</summary>
    private static readonly byte[] MovR8 = [0x49, 0xB8];

    private static readonly byte[] IsGuarded =
    [
        0x4C, 0x8B, 0x48, 0x28,                         // mov r9,[rax+28h] (ExceptionInformation[1], the address)
        0x4D, 0x2B, 0x48, 0x08,                         // sub r9,[r8+8] (low)
        0x0F, 0x82, 0, 0, 0, 0,                         // jb past
        0x4D, 0x3B, 0x48, 0x10,                         // cmp r9,[r8+10h] (span)
        0x0F, 0x83, 0, 0, 0, 0,                         // jae past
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
        0x85, 0xC0,                                     // test eax,eax
        0x0F, 0x84, 0, 0, 0, 0,                         // jz past (refused: not our page, report it)
        0xB8, 0xFF, 0xFF, 0xFF, 0xFF,                   // mov eax,-1 (EXCEPTION_CONTINUE_EXECUTION)
        0xC3,                                           // ret
    ];

    private static readonly byte* Header = (byte*)NativeMemory.AllocZeroed(HeaderBytes + ((nuint)RingEntries * EntryBytes));
    private static readonly object Gate = new();

    /// <summary>Held while a page's bit, protection and read-only mark change together (<see cref="Arm"/>, <see cref="Disarm"/>).</summary>
    private static readonly object Protect = new();
    private static ulong[] _readOnly = [];
    private static long _unguarded;
    private static uint _seen;
    private static long _lost;
    private static long _hits;
    private static long _armed;
    private static long _refused;

    /// <summary>Whether pages are guarded: <see cref="EntryCode"/> is emitted only then (set before the fault reporter installs).</summary>
    public static bool Enabled { get; set; }

    /// <summary>Whether a range was set (<see cref="SetRange"/>).</summary>
    public static bool Ready => Volatile.Read(ref *(ulong*)(Header + SpanOffset)) != 0;

    public static long Hits => Interlocked.Read(ref _hits);

    public static long Lost => Interlocked.Read(ref _lost);

    /// <summary>Times a page was made read-only.</summary>
    public static long Armed => Interlocked.Read(ref _armed);

    public static long Refused => Interlocked.Read(ref _refused);

    /// <summary>Hits on pages whose bit was clear at the drain: read-only without it, or disarmed since the write.</summary>
    public static long Unguarded => Interlocked.Read(ref _unguarded);

    /// <summary>The header, for a test of <see cref="EntryCode"/>: count, low, span, bitmap, then at + 64 entries of 16 bytes.</summary>
    public static byte* HeaderStart => Header;

    /// <summary>
    /// The handler's first instructions when <see cref="Enabled"/>, else none: a write access violation in the range
    /// makes the page read-write, appends {address, Rip} to the ring and returns EXCEPTION_CONTINUE_EXECUTION; anything
    /// else, or a page VirtualProtect refuses, falls through to the code that follows, rcx unchanged.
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
        int guarded = code.Count;
        code.AddRange(IsGuarded);

        code.AddRange(NoteAndUnprotect);
        code.AddRange(BitConverter.GetBytes((ulong)NativeLibrary.GetExport(NativeLibrary.Load("kernel32.dll"), "VirtualProtect")));
        int call = code.Count;
        code.AddRange(CallAndContinue);
        var jumps = FaultJumps.Concat(GuardedJumps.Select(at => guarded + at)).Concat(CallJumps.Select(at => call + at));

        foreach (int at in jumps)
        {
            BitConverter.GetBytes(code.Count - (at + JumpBytes)).CopyTo(CollectionsMarshal.AsSpan(code)[(at + JumpOpcodeBytes)..]);
        }

        return [.. code];
    }

    /// <summary>The range guarded pages lie in (every XMem reservation): the bitmaps are made for it once, before any page is armed.</summary>
    public static void SetRange(ulong low, ulong high)
    {
        lock (Gate)
        {
            if (Ready || high <= low)
            {
                return;
            }

            ulong pages = ((high - low) >> PageShift) + 1;
            ulong words = (pages + BitsPerWord - 1) / BitsPerWord;
            _readOnly = new ulong[words];
            *(ulong*)(Header + BitmapOffset) = (ulong)NativeMemory.AllocZeroed((nuint)(words * sizeof(ulong)));
            *(ulong*)(Header + LowOffset) = low;
            Volatile.Write(ref *(ulong*)(Header + SpanOffset), high - low);
        }
    }

    /// <summary>The page's index in the bitmaps; false outside the range.</summary>
    private static bool Index(nint page, out ulong index)
    {
        ulong low = *(ulong*)(Header + LowOffset);
        index = ((ulong)page - low) >> PageShift;

        return Ready && (ulong)page >= low && (ulong)page - low < *(ulong*)(Header + SpanOffset);
    }

    /// <summary>
    /// Arms the 64 KiB page at <paramref name="page"/> (a game address, mapped read-write): guarded first, then read-only,
    /// so a write in between does not fault unguarded. A page read-only already costs nothing. False outside the range or
    /// when VirtualProtect refuses.
    /// </summary>
    public static bool Arm(nint page)
    {
        if (!Index(page, out ulong index))
        {
            return false;
        }

        ulong bit = 1UL << (int)(index % BitsPerWord);
        ref ulong readOnly = ref _readOnly[index / BitsPerWord];

        if ((Volatile.Read(ref readOnly) & bit) != 0)
        {
            return true;
        }

        ulong* bitmap = *(ulong**)(Header + BitmapOffset);

        // With a disarm of the same page between the bit and the protection, the page was left read-only without its bit.
        lock (Protect)
        {
            Interlocked.Or(ref bitmap[index / BitsPerWord], bit);
            uint old;

            if (Kernel32.VirtualProtect((nint)((ulong)page & ~(PageBytes - 1)), (nuint)PageBytes, ReadOnly, &old) == 0)
            {
                Interlocked.And(ref bitmap[index / BitsPerWord], ~bit);
                Interlocked.Increment(ref _refused);

                return false;
            }

            Interlocked.Or(ref readOnly, bit);
        }

        Interlocked.Increment(ref _armed);

        return true;
    }

    /// <summary>
    /// Stops guarding the page at <paramref name="page"/> (a file read is about to write it, or the CPU writes it too
    /// often): read-write first, then unguarded. False when it was not guarded.
    /// </summary>
    public static bool Disarm(nint page)
    {
        if (!Index(page, out ulong index))
        {
            return false;
        }

        ulong bit = 1UL << (int)(index % BitsPerWord);
        ulong* bitmap = *(ulong**)(Header + BitmapOffset);

        lock (Protect)
        {
            if ((Volatile.Read(ref bitmap[index / BitsPerWord]) & bit) == 0)
            {
                return false;
            }

            uint old;
            _ = Kernel32.VirtualProtect((nint)((ulong)page & ~(PageBytes - 1)), (nuint)PageBytes, ReadWrite, &old);
            Interlocked.And(ref _readOnly[index / BitsPerWord], ~bit);
            Interlocked.And(ref bitmap[index / BitsPerWord], ~bit);
        }

        return true;
    }

    /// <summary>
    /// Calls <paramref name="written"/> once with each page a CPU write made read-write since the last drain (its game
    /// address), after clearing its read-only mark; <paramref name="lost"/> when the ring lost entries (every guarded byte
    /// must then be taken as written).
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
                ClearReadOnly();
                lost();
            }

            for (; _seen != count; _seen++)
            {
                byte* entry = Header + HeaderBytes + ((_seen % RingEntries) * EntryBytes);
                nint page = (nint)(*(ulong*)entry & ~(PageBytes - 1));

                if (Unmark(page))
                {
                    written(page);
                }
                else if (!Guarded(page))
                {
                    // A read-only page without its bit: let through, and its bytes may be a texture's.
                    Interlocked.Increment(ref _unguarded);
                    written(page);
                }
            }
        }
    }

    /// <summary>Clears the page's read-only mark; false when it was clear already (a second hit of the same write).</summary>
    private static bool Unmark(nint page)
    {
        if (!Index(page, out ulong index))
        {
            return false;
        }

        ulong bit = 1UL << (int)(index % BitsPerWord);

        return (Interlocked.And(ref _readOnly[index / BitsPerWord], ~bit) & bit) != 0;
    }

    /// <summary>Whether the page's bit is set.</summary>
    internal static bool Guarded(nint page)
    {
        if (!Index(page, out ulong index))
        {
            return false;
        }

        ulong* bitmap = *(ulong**)(Header + BitmapOffset);

        return (Volatile.Read(ref bitmap[index / BitsPerWord]) & (1UL << (int)(index % BitsPerWord))) != 0;
    }

    /// <summary>After a lost hit no read-only mark can be trusted: the next arming of each page protects it again.</summary>
    private static void ClearReadOnly()
    {
        Array.Clear(_readOnly);
    }
}
