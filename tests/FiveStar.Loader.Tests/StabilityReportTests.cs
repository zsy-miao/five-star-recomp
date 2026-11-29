// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using FiveStar.Loader.Diagnostics;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>The stability report: a hard row above 0 fails a boot, in the log and in stability.json.</summary>
public sealed class StabilityReportTests
{
    private const int Waits = 1;
    private const int Pages = 4;
    private const int Skipped = 9;

    [Fact]
    public void A_hard_row_above_zero_fails_and_is_named_in_the_block_and_the_sample_line()
    {
        long timeouts = 0;
        var report = new StabilityReport();
        report.Add(Skipped, "draws for a stand-in", false, () => 470461);
        report.Add(Waits, "released unmet past a present", true, () => 0);
        report.Add(Waits, "by the timeout", true, () => timeouts, () => "PS_Sky x2");
        report.Add(Pages, "guard hits without a bit", true, () => null);

        Assert.False(report.Fails());
        Assert.Equal("stability: I1 0 I4 - I9 470461", report.Compact());
        Assert.Equal("[stability] => PASS: 2 hard rows at 0, 1 rows not counted", report.Block()[^1]);

        timeouts = 2;

        Assert.True(report.Fails());
        Assert.Equal("stability: I1 2! I4 - I9 470461", report.Compact());
        Assert.Equal(
            [
                "[stability] I1 waits: released unmet past a present 0, by the timeout 2 (PS_Sky x2)",
                "[stability] I4 pages: guard hits without a bit -",
                "[stability] I9 skipped work: draws for a stand-in 470461",
                "[stability] => FAIL: I1 by the timeout 2",
            ],
            report.Block());
    }

    [Fact]
    public void The_file_holds_every_row_with_its_invariant_count_and_whether_the_boot_ended()
    {
        var report = new StabilityReport();
        report.Add(Waits, "by the timeout", true, () => 3, () => "PS_Sky x3");
        report.Add(Pages, "lost", true, () => null);
        string path = Path.Combine(Path.GetTempPath(), $"stability-{Guid.NewGuid():N}.json");

        try
        {
            report.Write(path, ended: true, presents: 1700);
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = json.RootElement;
            var rows = root.GetProperty("rows");

            Assert.True(root.GetProperty("ended").GetBoolean());
            Assert.Equal(1700, root.GetProperty("presents").GetInt64());

            Assert.Equal("I1", rows[0].GetProperty("invariant").GetString());
            Assert.Equal(3, rows[0].GetProperty("count").GetInt64());
            Assert.True(rows[0].GetProperty("hard").GetBoolean());
            Assert.Equal("PS_Sky x3", rows[0].GetProperty("detail").GetString());
            Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("count").ValueKind);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
