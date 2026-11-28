// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>The DirectStorage values (<see cref="StorageMetric"/>, cumulative) when a census was written.</summary>
/// <param name="Seconds">Seconds since the loader started.</param>
/// <param name="Values">One value per <see cref="StorageMetrics.Count"/>.</param>
public sealed record CensusStorageRow(double Seconds, long[] Values)
{
    public long this[StorageMetric metric] => Values[(int)metric];
}
