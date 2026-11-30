// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Diagnostics;

/// <summary>
/// One row of the <see cref="StabilityReport"/>: a count that is 0 while invariant <paramref name="Invariant"/> holds.
/// </summary>
/// <param name="Invariant">The invariant's number: I1 is 1.</param>
/// <param name="Name">What is counted.</param>
/// <param name="Hard">Whether any count fails the gate.</param>
/// <param name="Read">The count now; null while nothing counts it (its check is off, its device not made).</param>
/// <param name="Detail">What the count is made of (the pipelines, the slots), or null.</param>
/// <param name="Information">A count that says how much happened, not that something went wrong: it is shown, never summed.</param>
internal sealed record StabilityRow(int Invariant, string Name, bool Hard, Func<long?> Read, Func<string?>? Detail, bool Information);
