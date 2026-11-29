// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Whether a submission has finished on the GPU: its queue's shim fence (<see cref="ListSubmissions"/>) has reached the
/// value signalled after it. Memory of the loader's own that a submission reads is reused only after that.
/// </summary>
internal static unsafe class SubmissionFences
{
    /// <summary>ID3D12Fence::GetCompletedValue (d3d12.h).</summary>
    private const int GetCompletedValueSlot = 8;

    /// <summary>The value <paramref name="fence"/> has reached.</summary>
    [HotPath]
    public static ulong Completed(nint fence)
    {
        return ((delegate* unmanaged<nint, ulong>)ComObject.Slot(fence, GetCompletedValueSlot))(fence);
    }

    /// <summary>Whether <paramref name="fence"/> has reached <paramref name="value"/>; true without a fence (nothing was submitted).</summary>
    [HotPath]
    public static bool Passed(nint fence, ulong value)
    {
        return fence == 0 || Completed(fence) >= value;
    }
}
