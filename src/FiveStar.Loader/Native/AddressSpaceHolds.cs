// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Native;

/// <summary>
/// Steers a mapping whose address the caller cannot choose (a driver heap's CPU mapping, which the driver makes at
/// CreateHeap: on an RTX 4090, holding only around Map or CreatePlacedResource missed, and heaps under 32 MiB come from
/// a mapping the driver already has, so they cannot be steered at all) into one hole of the
/// address space: every other free stretch the mapping would fit in is reserved for the moment of the call, less a
/// margin at its start for the small mappings a driver makes meanwhile. The idea is XCL's, which reported it working
/// on NVIDIA and that a window under 1 GiB needs the stretches down to its own size held (facts only, no code).
/// </summary>
internal static unsafe class AddressSpaceHolds
{
    /// <summary>Stretches of this size are held whatever the hole's size: a mapping may be made of parts.</summary>
    private const ulong AlwaysHeld = 1UL << 30;

    /// <summary>The most left free at the start of a stretch; always under half the hole, so the mapping cannot land there.</summary>
    private const ulong LargestMargin = 256UL << 20;

    /// <summary>The allocation granularity (64 KiB): reservations start on it.</summary>
    private const ulong Granularity = 0x10000;

    /// <summary>The end of the user address space on x64 (winnt.h MM_HIGHEST_USER_ADDRESS, rounded down to the granularity).</summary>
    private const ulong Top = 0x7FFF_FFFE_0000;

    /// <summary>One VirtualAlloc reserves at most this much here; a longer stretch takes several.</summary>
    private const ulong LargestReservation = 1UL << 40;

    /// <summary>winnt.h MEM_FREE.</summary>
    private const uint MemFree = 0x10000;

    /// <summary>
    /// Reserves the free stretches a mapping of <paramref name="size"/> bytes fits in, outside the free range
    /// [<paramref name="hole"/>, <paramref name="hole"/> + <paramref name="size"/>). The bases returned go to <see cref="Release"/>.
    /// </summary>
    public static List<nint> Take(nint hole, ulong size)
    {
        var held = new List<nint>();
        ulong least = Math.Min(size, AlwaysHeld);
        ulong margin = Math.Min(LargestMargin, size >> 1) & ~(Granularity - 1);

        ulong holeStart = (ulong)hole;
        ulong holeEnd = holeStart + size;
        ulong cursor = Granularity;
        nint process = Kernel32.GetCurrentProcess();
        MemoryBasicInformation info;

        while (cursor < Top && Kernel32.VirtualQueryEx(process, (nint)cursor, &info, (nuint)sizeof(MemoryBasicInformation)) != 0)
        {
            ulong start = (ulong)info.BaseAddress;
            ulong end = Math.Min(start + info.RegionSize, Top);
            cursor = end;

            if (info.State != MemFree || end - start < least)
            {
                continue;
            }

            // The hole is free too and lies inside one stretch: what is before it and what is after it are held apart.
            ulong first = ((start + Granularity - 1) & ~(Granularity - 1)) + margin;
            Reserve(first, Math.Min(end, holeStart), held);
            Reserve(Math.Max(first, holeEnd), end, held);
        }

        return held;
    }

    /// <summary>Frees what <see cref="Take"/> reserved.</summary>
    public static void Release(List<nint> held)
    {
        foreach (nint reservation in held)
        {
            _ = Kernel32.VirtualFree(reservation, 0, Win32Constants.MemRelease);
        }

        held.Clear();
    }

    private static void Reserve(ulong start, ulong end, List<nint> held)
    {
        while (start < end)
        {
            ulong bytes = Math.Min(end - start, LargestReservation);
            nint reservation = Kernel32.VirtualAlloc((nint)start, (nuint)bytes, Win32Constants.MemReserve, Win32Constants.PageNoAccess);

            if (reservation != 0)
            {
                held.Add(reservation);
            }

            start += bytes;
        }
    }
}
