// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// What <c>--snapshot-self-check</c> keeps of a recording in its command list's wrapper: the user-data blocks bound
/// last at each bind point, how far the ring had come at the recording's first block, and how often it was submitted.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ListSelfCheck
{
    /// <summary>Offset in the command-list wrapper, past <see cref="ListIndirectBatch"/> (0x1B00 to 0x1BD8).</summary>
    public const int Offset = 0x1C00;

    /// <summary>The GPU address of the block the graphics and the compute bind point read; 0 for none yet.</summary>
    public ulong GraphicsBlock;
    public ulong ComputeBlock;

    /// <summary><see cref="Binding.UserDataRing.Sequence"/> after the recording's first block; 0 before it.</summary>
    public long FirstSequence;

    /// <summary>Submissions of this recording so far.</summary>
    public int Runs;

    public static ListSelfCheck* Of(XboxObject* list)
    {
        return (ListSelfCheck*)((byte*)list + Offset);
    }
}
