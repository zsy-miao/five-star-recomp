// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Graphics.Replay;

/// <summary>The device refused a replay's compute pipeline: the candidate cannot run there (not a driver fault mid-run).</summary>
public sealed class ReplayPipelineException : Exception
{
    public ReplayPipelineException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
