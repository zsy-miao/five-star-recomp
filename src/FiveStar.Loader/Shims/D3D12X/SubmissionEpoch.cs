// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>One submission in <see cref="SubmissionEpochs"/>: once handed to its queue, the fence value it has finished at.</summary>
internal readonly struct SubmissionEpoch
{
    public SubmissionEpoch(nint fence, ulong value)
    {
        Fence = fence;
        Value = value;
        Ended = true;
    }

    public nint Fence { get; }

    public ulong Value { get; }

    /// <summary>False while the submission is still being prepared.</summary>
    public bool Ended { get; }
}
