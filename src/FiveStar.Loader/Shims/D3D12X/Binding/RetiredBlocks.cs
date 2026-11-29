// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// The user-data chunks of a recording its list has left (<see cref="UserDataRing.Release"/>): the first of their chain,
/// and the fence value at which the recording's last submission has finished.
/// </summary>
internal readonly struct RetiredBlocks
{
    public RetiredBlocks(uint head, nint fence, ulong value)
    {
        Head = head;
        Fence = fence;
        Value = value;
    }

    public uint Head { get; }

    public nint Fence { get; }

    public ulong Value { get; }
}
