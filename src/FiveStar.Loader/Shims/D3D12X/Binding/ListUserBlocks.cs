// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// The user-data blocks a command list's recording holds (<see cref="UserDataRing"/>), kept in its wrapper: the chunk
/// it takes blocks from, which heads the chain of its chunks, and the blocks used of it. Reset hands the chain back.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ListUserBlocks
{
    /// <summary>Offset in the command-list wrapper, past <see cref="DebugLayer.ListSelfCheck"/> (0x1C00 to 0x1C20).</summary>
    public const int Offset = 0x1D00;

    /// <summary>The 1-based id of the chunk in use; 0 before the recording's first block.</summary>
    public uint Head;

    public uint Used;

    /// <summary>Pieces of the <see cref="UploadArena"/> the recording holds (list slot 148).</summary>
    public int Uploads;

    public static ListUserBlocks* Of(XboxObject* list)
    {
        return (ListUserBlocks*)((byte*)list + Offset);
    }
}
