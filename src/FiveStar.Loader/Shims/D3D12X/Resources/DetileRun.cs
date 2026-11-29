// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Bytes of a texture's mip the GPU reads in one piece: <paramref name="Bytes"/> from <paramref name="Start"/> (from the
/// mip's first byte) lie at <paramref name="Offset"/> of desktop buffer <paramref name="Buffer"/>, a view of the address
/// map over the section that holds them (<see cref="Binding.GameMemoryViews.Locate"/>).
/// </summary>
internal readonly record struct DetileRun(nint Buffer, ulong Offset, ulong Start, ulong Bytes);
