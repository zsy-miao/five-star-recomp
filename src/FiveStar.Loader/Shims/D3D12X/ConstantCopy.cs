// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// One source of <see cref="ConstantCopies"/>: its console address and size, where its copy lies in the buffer, the
/// present at which a view was last made over it, and for a source in one page of the page store where the store holds
/// it and the frame that was mapped there then (<see cref="IConstantSource.TryResolve"/>); <see cref="Frame"/> 0 for
/// any other source.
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

    public long Present { get; init; }

    /// <summary>The page store's view of the source (never unmapped).</summary>
    public nint Window { get; init; }

    /// <summary>The CPU address whose mapped frame tells whether <see cref="Window"/> still holds the source.</summary>
    public nint Cpu { get; init; }

    /// <summary>The frame mapped at <see cref="Cpu"/> when the source was resolved; 0 when it lies outside the page store.</summary>
    public ulong Frame { get; init; }

    /// <summary>The source was found in the page store once: while it is not there now, it is looked for again at each read.</summary>
    public bool Paged { get; init; }

    /// <summary>The copy with a view made over it at <paramref name="present"/>.</summary>
    public ConstantCopy At(long present)
    {
        return this with { Present = present };
    }

    /// <summary>The copy whose source lies at <paramref name="window"/>, frame <paramref name="frame"/> mapped at <paramref name="cpu"/> (0: not in the store now).</summary>
    public ConstantCopy In(nint window, nint cpu, ulong frame)
    {
        return this with { Window = window, Cpu = cpu, Frame = frame, Paged = Paged || frame != 0 };
    }
}
