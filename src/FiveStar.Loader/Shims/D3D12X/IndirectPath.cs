// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>How an ExecuteIndirect ran (<see cref="MeshRecordCensus"/> counts mesh records by it).</summary>
internal enum IndirectPath
{
    /// <summary>Not run: dropped by the null-address check.</summary>
    Dropped,

    /// <summary>On the game's own records (<see cref="IndirectDirect"/>).</summary>
    Direct,

    /// <summary>On records a gather prelude clamped (<see cref="IndirectGather"/>).</summary>
    Gathered,

    /// <summary>On records a clamp batch clamped (<see cref="IndirectBatch"/>).</summary>
    Batched,

    /// <summary>On records a clamp pass of its own clamped (<see cref="IndirectClamp"/>).</summary>
    Clamped,

    /// <summary>Through the mesh launch stage (<c>--mesh-launch</c>).</summary>
    Launched,

    /// <summary>On the game's records because the clamp could not run.</summary>
    Unclamped,

    /// <summary>No ExecuteIndirect: the game's own DispatchMesh call (list slot 129), its counts passed by value.</summary>
    Called,
}
