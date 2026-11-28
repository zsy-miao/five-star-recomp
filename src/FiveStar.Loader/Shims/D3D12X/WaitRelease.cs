// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>Why a pending memory wait went before memory held its value (<see cref="MemoryWaitReleases"/>).</summary>
internal enum WaitRelease
{
    /// <summary>Every queue's waits at a present (<see cref="Present.PresentSlots"/>).</summary>
    Present,

    /// <summary>The present throttle waited 250 ms (<see cref="Present.GpuFrameThrottle"/>).</summary>
    Throttle,

    /// <summary>The CPU was about to block on the waiting queue (<see cref="ListSubmissions"/>).</summary>
    CpuBlock,

    /// <summary>The 5 s timeout (<see cref="MemoryWaits.TimeoutMilliseconds"/>); the address is not waited for again.</summary>
    Timeout,
}
