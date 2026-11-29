// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Cli.Stability;

/// <summary>One row of a boot's stability.json: <paramref name="Count"/> is null when nothing counted it.</summary>
internal sealed record StabilityRowCount(string Invariant, string Name, bool Hard, long? Count, string? Detail)
{
    /// <summary>Whether the row fails the gate: a hard row above 0.</summary>
    public bool Fails => Hard && Count is > 0;
}
