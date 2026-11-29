// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims;

/// <summary>
/// The MemoryType field of XALLOC_ATTRIBUTES (bits 29..32, GDK xmem.h) and what XMemAlloc was asked for per type: the
/// class the title declares for a block (CPU cache mode, GPU access), which chooses its home
/// (docs/physical-memory.md). Counted always; two interlocked adds per allocation.
/// </summary>
internal static class XMemMemoryTypes
{
    public const int Count = 16;

    private const int Shift = 29;
    private const ulong Mask = 0xF;
    private const int MebibyteShift = 20;

    /// <summary>Types whose CPU mapping is write-combined: graphics write-combined (1), the same GPU read-only (2), command memory (5), physical (8), GPU-executable (0xC).</summary>
    private const int WriteCombinedTypes = (1 << 1) | (1 << 2) | (1 << 5) | (1 << 8) | (1 << 0xC);

    /// <summary>Types the GPU may only read: 2, cached read-only (4), shader code (0xB).</summary>
    private const int GpuReadOnlyTypes = (1 << 2) | (1 << 4) | (1 << 0xB);

    /// <summary>Types without GPU access: the cached heap (0) and the physical types (7 to 9).</summary>
    private const int CpuOnlyTypes = (1 << 0) | (1 << 7) | (1 << 8) | (1 << 9);

    /// <summary>PAGE_READWRITE, PAGE_WRITECOMBINE, PAGE_GRAPHICS_READONLY, PAGE_GRAPHICS_READWRITE (winnt.h).</summary>
    private const uint ReadWrite = 0x4;
    private const uint WriteCombine = 0x400;
    private const uint GraphicsReadOnly = 0x1000;
    private const uint GraphicsReadWrite = 0x2000;

    private static readonly long[] Calls = new long[Count];
    private static readonly long[] Bytes = new long[Count];

    /// <summary>The memory type of <paramref name="attributes"/>.</summary>
    [HotPath]
    public static int Of(ulong attributes)
    {
        return (int)((attributes >> Shift) & Mask);
    }

    /// <summary>The protection XMemVirtualAlloc would be given for memory of <paramref name="type"/>: the census classes blocks by it.</summary>
    public static uint Protection(int type)
    {
        uint protect = ReadWrite;

        if ((WriteCombinedTypes & (1 << type)) != 0)
        {
            protect |= WriteCombine;
        }

        if ((CpuOnlyTypes & (1 << type)) != 0)
        {
            return protect;
        }

        if ((GpuReadOnlyTypes & (1 << type)) != 0)
        {
            return protect | GraphicsReadOnly;
        }

        return protect | GraphicsReadWrite;
    }

    /// <summary>Counts one allocation of <paramref name="size"/> bytes with <paramref name="attributes"/>.</summary>
    [HotPath]
    public static void Note(nuint size, ulong attributes)
    {
        int type = Of(attributes);
        Interlocked.Increment(ref Calls[type]);
        Interlocked.Add(ref Bytes[type], (long)size);
    }

    /// <summary>Allocations and bytes asked for with <paramref name="type"/> so far.</summary>
    public static (long Calls, long Bytes) Asked(int type)
    {
        return (Interlocked.Read(ref Calls[type]), Interlocked.Read(ref Bytes[type]));
    }

    /// <summary>"XMemAlloc by memory type: 0: 1234 calls, 56 MiB; ..." over the types asked for.</summary>
    public static string Summary
    {
        get
        {
            var parts = new List<string>();

            for (int type = 0; type < Count; type++)
            {
                var (calls, bytes) = Asked(type);

                if (calls != 0)
                {
                    parts.Add($"{type}: {calls} calls, {bytes >> MebibyteShift} MiB");
                }
            }

            return "XMemAlloc by memory type: " + string.Join("; ", parts);
        }
    }
}
