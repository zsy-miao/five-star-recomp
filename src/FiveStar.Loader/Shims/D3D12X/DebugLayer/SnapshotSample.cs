// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// One thing <c>--snapshot-self-check</c> looks at again when its recording is submitted. Descriptor records:
/// <paramref name="First"/> is the first record's index in the view heap and <paramref name="Count"/> how many. A
/// user-data block: its GPU address in <paramref name="First"/> and the dwords uploaded in <paramref name="Data"/>. An
/// address: the console address in <paramref name="First"/>, the table record it is the base of in
/// <paramref name="Count"/>, and the desktop <paramref name="Buffer"/> and <paramref name="Offset"/> it resolved to at
/// the draw (no buffer: unmapped).
/// </summary>
internal readonly record struct SnapshotSample(SnapshotCopy Copy, SnapshotPlace Place, ulong First, uint Count, nint Buffer, ulong Offset, uint[]? Data);
