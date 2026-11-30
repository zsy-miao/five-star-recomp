// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Pipelines;

/// <summary>What the loader does with a pipeline after its pipeline host ended (<see cref="PipelineHost.FollowUp"/>).</summary>
internal enum PipelineHostFollowUp
{
    /// <summary>The loader creates it itself: from the driver's cache when the host built it, else by compiling it.</summary>
    LoaderBuilds,

    /// <summary>A stand-in for now, built again later (the out-of-memory retries): the host had less than the most it may get.</summary>
    RetryLater,

    /// <summary>A stand-in for this boot: the driver crashed, or the compile passed the most any host may take.</summary>
    StaysStandIn,
}
