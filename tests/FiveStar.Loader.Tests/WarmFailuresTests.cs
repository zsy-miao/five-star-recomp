// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Pipelines;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// A refusal a warm-up recorded keeps later runs from the pipeline only while it can still hold: a run on an RTX 5090
/// skipped all 125 of its candidates for out-of-memory lines of earlier runs and built none.
/// </summary>
public sealed class WarmFailuresTests
{
    private const uint Nvidia = 0x10DE;
    private const int InvalidArgument = unchecked((int)0x80070057);

    private static readonly DateTime Today = new(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_recorded_refusal_holds_only_for_the_same_build_driver_and_root_signature_within_a_week()
    {
        var stamp = WarmFailures.Stamp("1.0.0+abc", Nvidia, 0x2000, [1, 2]);

        string[] lines =
        [
            WarmFailures.Line("held", InvalidArgument, stamp, Today.AddDays(-2), "cs_a"),
            WarmFailures.Line("memory", HResult.OutOfMemory, stamp, Today, "cs_b"),
            WarmFailures.Line("old", InvalidArgument, stamp, Today.AddDays(-8), "ps_c + ms_d"),
            WarmFailures.Line("build", InvalidArgument, WarmFailures.Stamp("1.0.0+def", Nvidia, 0x2000, [1, 2]), Today, "cs_e"),
            WarmFailures.Line("driver", InvalidArgument, WarmFailures.Stamp("1.0.0+abc", Nvidia, 0x2001, [1, 2]), Today, "cs_f"),
            WarmFailures.Line("options", InvalidArgument, WarmFailures.Stamp("1.0.0+abc", Nvidia, 0x2000, [3]), Today, "cs_g"),
            "unstamped 0x80070057 cs_h",
        ];

        Assert.Equal(["held"], WarmFailures.Holding(lines, stamp, Today));
    }

    [Fact]
    public void Stamped_lines_past_a_week_leave_the_file_and_unstamped_ones_stay()
    {
        // Every loader build records under its own stamp, so the file grows with each; a line past its week holds for
        // no run. Lines of builds before the stamp stay: their warm-ups still read them.
        var path = Path.Combine(Path.GetTempPath(), $"fivestar-warm-failures-{Guid.NewGuid():N}.txt");
        var stamp = WarmFailures.Stamp("build", Nvidia, 0x2000, [1]);

        try
        {
            string[] lines =
            [
                WarmFailures.Line("recent", InvalidArgument, stamp, Today.AddDays(-7), "cs_a"),
                WarmFailures.Line("old", InvalidArgument, stamp, Today.AddDays(-8), "cs_b"),
                "unstamped 0x80070057 cs_c",
            ];
            string[] kept = [lines[0], lines[2]];
            File.WriteAllLines(path, lines);

            Assert.Equal(1, WarmFailures.Prune(path, Today));
            Assert.Equal(kept, File.ReadAllLines(path));
            Assert.Equal(0, WarmFailures.Prune(path, Today));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void The_summary_counts_skips_for_a_recorded_refusal_apart_from_cached_ones()
    {
        var tally = new WarmTally();
        tally.Count(WarmOutcome.Skipped);
        tally.Count(WarmOutcome.SkippedRefused);
        tally.Count(WarmOutcome.SkippedRefused);

        Assert.Contains("1 skipped (cached, repeated or held), 2 skipped for a refusal an earlier run recorded", tally.Summary, StringComparison.Ordinal);
        Assert.True(new FiveStar.Loader.Host.CommandLineParser(["--warm-retry-failures"]).Parse().WarmRetryFailures);
    }
}
