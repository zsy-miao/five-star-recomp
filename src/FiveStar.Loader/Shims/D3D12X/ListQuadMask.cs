// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The quad sample mask a command list last set (list slot 142, <see cref="QuadSampleMasks"/>), kept in its wrapper as
/// the bits it clears, so a new recording (zeroed) covers every sample.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ListQuadMask
{
    /// <summary>Offset in the command-list wrapper, past <see cref="Binding.ListUserBlocks"/> (0x1D00 to 0x1D0C).</summary>
    public const int Offset = 0x1D40;

    /// <summary>The complement of the mask: 0 for the default, every sample of the quad.</summary>
    public ulong Cleared;

    public static ListQuadMask* Of(XboxObject* list)
    {
        return (ListQuadMask*)((byte*)list + Offset);
    }
}
