// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Pipelines;

/// <summary>What the warm-up did with one pipeline.</summary>
internal enum WarmOutcome
{
    /// <summary>The driver built it and the cache stored it.</summary>
    Built,

    /// <summary>The cache already had it, another record makes the same pipeline, or --skip-pipelines or ray tracing holds it.</summary>
    Skipped,

    /// <summary>A shader has no translated program (the game's creation fails the same way).</summary>
    Untranslated,

    /// <summary>The driver refused it.</summary>
    Refused,

    /// <summary>A heavy pipeline left out for lack of memory; the next run tries again.</summary>
    Deferred,

    /// <summary>The cache had it and it was loaded (<c>--warm-load-cached</c>): the driver compiled it into its own shader cache.</summary>
    Loaded,

    /// <summary>Not tried: an earlier run recorded the driver's refusal, which still holds (<see cref="WarmFailures"/>).</summary>
    SkippedRefused,
}
