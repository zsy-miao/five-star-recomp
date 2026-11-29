// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// Where <c>--snapshot-self-check</c> looked: the list (a wrapper), the desktop pipeline bound, the present the work was
/// recorded in and its number among the list's draws, dispatches and indirect executions.
/// </summary>
internal readonly record struct SnapshotPlace(nint List, nint Pipeline, long Present, int Operation);
