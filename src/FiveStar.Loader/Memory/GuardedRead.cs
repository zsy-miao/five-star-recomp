// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;

namespace FiveStar.Loader.Memory;

/// <summary>
/// Reads of title memory that may not be mapped or readable now (a diagnostic looking at what the game holds): through
/// ReadProcessMemory on this process, which fails instead of faulting. A direct read of such memory ended a run with an
/// access violation (issue #64, <c>--snapshot-self-check</c>).
/// </summary>
internal static unsafe class GuardedRead
{
    /// <summary>Copies <paramref name="bytes"/> from <paramref name="address"/>; false when any of them cannot be read.</summary>
    public static bool TryCopy(nint address, void* destination, nuint bytes)
    {
        if (address == 0 || bytes == 0)
        {
            return false;
        }

        nuint read = 0;

        return Kernel32.ReadProcessMemory(Kernel32.GetCurrentProcess(), address, destination, bytes, &read) != 0 && read == bytes;
    }
}
