// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Where <see cref="ConstantCopies"/> reads its sources. Never through a pointer into the game's own views checked
/// earlier: the game unmaps its pages on other threads, and a submission that re-read a source unmapped after its check
/// faulted in ConstantCopies.Again.
/// </summary>
internal unsafe interface IConstantSource
{
    /// <summary>
    /// The page store's view of the range at console <paramref name="address"/> when it lies in one mapped page of an
    /// XMem reservation (<paramref name="window"/>: never unmapped), and the CPU address and frame that tell whether it
    /// is still that page (<see cref="FrameAt"/>); false for any other range.
    /// </summary>
    bool TryResolve(ulong address, ulong size, out nint window, out nint cpu, out ulong frame);

    /// <summary>The frame mapped at CPU address <paramref name="cpu"/> now; 0 when none is.</summary>
    ulong FrameAt(nint cpu);

    /// <summary>Copies the range into <paramref name="destination"/> some other safe way; false when it cannot be read.</summary>
    bool TryRead(ulong address, ulong size, byte* destination);
}
