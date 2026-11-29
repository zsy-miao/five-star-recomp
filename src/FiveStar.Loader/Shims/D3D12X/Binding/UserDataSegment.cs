// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>One upload buffer of the <see cref="UserDataRing"/>: the desktop buffer (0 over plain memory), its mapped bytes and its GPU address.</summary>
internal readonly unsafe struct UserDataSegment
{
    public UserDataSegment(nint buffer, byte* data, ulong gpu)
    {
        Buffer = buffer;
        Data = data;
        Gpu = gpu;
    }

    public nint Buffer { get; }

    public byte* Data { get; }

    public ulong Gpu { get; }
}
