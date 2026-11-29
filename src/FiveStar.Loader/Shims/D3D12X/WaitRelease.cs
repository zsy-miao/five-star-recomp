// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>Why a pending memory wait went before memory held its value (<see cref="MemoryWaitReleases"/>).</summary>
internal enum WaitRelease
{
    /// <summary>
    /// Waits held past a present (<see cref="Present.PresentSlots"/>), once no list was submitted for a while
    /// (<see cref="MemoryWaits.PresentIdleMilliseconds"/>).
    /// </summary>
    Present,

    /// <summary>Waits held past a present for <see cref="MemoryWaits.PresentHoldMilliseconds"/> while lists were still submitted.</summary>
    PresentHold,

    /// <summary>The present throttle waited 250 ms (<see cref="Present.GpuFrameThrottle"/>).</summary>
    Throttle,

    /// <summary>The CPU was about to block on the waiting queue (<see cref="ListSubmissions"/>).</summary>
    CpuBlock,

    /// <summary>The present recorder was about to block on the present queue (<see cref="Present.PresentRecorder"/>).</summary>
    PresentBlock,

    /// <summary>The 5 s timeout (<see cref="MemoryWaits.TimeoutMilliseconds"/>); the address is not waited for again.</summary>
    Timeout,
}
