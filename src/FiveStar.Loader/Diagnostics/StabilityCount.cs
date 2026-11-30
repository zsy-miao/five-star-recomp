// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Diagnostics;

/// <summary>A <see cref="StabilityRow"/> as read at one moment; <paramref name="Count"/> is null when nothing counted it.</summary>
internal readonly record struct StabilityCount(int Invariant, string Name, bool Hard, long? Count, string? Detail, bool Information)
{
    /// <summary>Whether this row fails the gate.</summary>
    public bool Fails => Hard && Count is > 0;
}
