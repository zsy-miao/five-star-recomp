// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>A buffer in an <see cref="IndirectBufferPool"/>: its size, and the fence value after which no recording reads it.</summary>
internal readonly struct IndirectBuffer
{
    public IndirectBuffer(nint buffer, ulong bytes, nint fence, ulong value)
    {
        Buffer = buffer;
        Bytes = bytes;
        Fence = fence;
        Value = value;
    }

    public nint Buffer { get; }

    public ulong Bytes { get; }

    public nint Fence { get; }

    public ulong Value { get; }
}
