// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// One allocation of the <see cref="UploadArena"/>: where it starts, the list whose recording holds it and, once that
/// list was reset, the fence value at which the recording's last submission has finished (no fence: it never ran).
/// </summary>
internal readonly struct UploadPiece
{
    public UploadPiece(ulong start, nint list)
        : this(start, list, false, 0, 0)
    {
    }

    private UploadPiece(ulong start, nint list, bool released, nint fence, ulong value)
    {
        Start = start;
        List = list;
        Released = released;
        Fence = fence;
        Value = value;
    }

    public ulong Start { get; }

    public nint List { get; }

    public bool Released { get; }

    public nint Fence { get; }

    public ulong Value { get; }

    /// <summary>The piece after its list's Reset.</summary>
    public UploadPiece Release(nint fence, ulong value)
    {
        return new UploadPiece(Start, List, true, fence, value);
    }
}
