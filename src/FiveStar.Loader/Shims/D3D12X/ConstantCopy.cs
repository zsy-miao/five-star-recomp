// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// One source of <see cref="ConstantCopies"/>: its console address and size, where its copy lies in the buffer, and the
/// present at which a view was last made over it.
/// </summary>
internal readonly struct ConstantCopy
{
    public ConstantCopy(ulong source, uint bytes, ulong offset, long present)
    {
        Source = source;
        Bytes = bytes;
        Offset = offset;
        Present = present;
    }

    public ulong Source { get; }

    public uint Bytes { get; }

    public ulong Offset { get; }

    public long Present { get; }

    /// <summary>The copy with a view made over it at <paramref name="present"/>.</summary>
    public ConstantCopy At(long present)
    {
        return new ConstantCopy(Source, Bytes, Offset, present);
    }
}
