// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Memory;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>The census's accesses by pipeline: each pipeline's allocations, the most named first.</summary>
public sealed class CensusPassesTests
{
    [Fact]
    public void A_pipelines_accesses_are_reported_by_allocation_most_first_and_a_new_allocation_is_found()
    {
        var allocations = new CensusAllocations();
        var passes = new CensusPasses(allocations);
        allocations.Add(0x10000000, 0x1000000, "pages", 0x20406000, 0x27, 0x2004);

        passes.Add(1, 0x10000100, 0x40, write: false);
        passes.Add(1, 0x10000200, 0x40, write: true);
        allocations.Add(0x20000000, 0x1000000, "commit", 0x20003000, 0x283, 0x2404);
        passes.Add(1, 0x20000000, 0x10, write: false);
        passes.Add(1, 0x20000010, 0x10, write: false);
        passes.Add(1, 0x20000020, 0x10, write: false);

        passes.Add(2, 0x30000000, 0x10, write: false);

        string report = passes.Report(pipeline => $"pass{pipeline}");

        Assert.Contains("pass1: 5 accesses; [#1 0x20000000 0x1000000 commit protect 0x2404] 3 reads 0 writes 48 bytes named; [#0 0x10000000 0x1000000 pages protect 0x2004] 1 reads 1 writes 128 bytes named", report, StringComparison.Ordinal);
        Assert.Contains("pass2: 1 accesses; [outside every allocation] 1 reads 0 writes 16 bytes named", report, StringComparison.Ordinal);
    }
}
