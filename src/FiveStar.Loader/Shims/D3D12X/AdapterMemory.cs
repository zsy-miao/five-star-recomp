// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// What the device says of its adapter's memory (D3D12_FEATURE_ARCHITECTURE). On a unified-memory adapter (an
/// integrated GPU, a handheld) system memory is the GPU's own memory: a heap opened in place over game memory is read
/// at full speed, there is no video memory to move it to, and a GPU upload heap would only be a second allocation of
/// the same RAM. So the video-memory homes of game memory (<see cref="BarHeapMemory"/>) apply to discrete adapters only.
/// </summary>
internal static unsafe class AdapterMemory
{
    /// <summary>ID3D12Device::CheckFeatureSupport and D3D12_FEATURE_ARCHITECTURE (d3d12.h).</summary>
    private const int CheckFeatureSupportSlot = 13;
    private const int ArchitectureFeature = 1;

    /// <summary>Whether <paramref name="device"/>'s adapter has unified memory (UMA or cache-coherent UMA); false when the query fails.</summary>
    public static bool Unified(nint device)
    {
        var architecture = default(Architecture);
        var check = (delegate* unmanaged<nint, int, void*, uint, int>)ComObject.Slot(device, CheckFeatureSupportSlot);
        int hr = check(device, ArchitectureFeature, &architecture, (uint)sizeof(Architecture));

        return !HResult.Failed(hr) && (architecture.Unified != 0 || architecture.CacheCoherentUnified != 0);
    }

    /// <summary>D3D12_FEATURE_DATA_ARCHITECTURE (d3d12.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Architecture
    {
        public uint NodeIndex;
        public int TileBasedRenderer;
        public int Unified;
        public int CacheCoherentUnified;
    }
}
