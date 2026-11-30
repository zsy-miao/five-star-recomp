// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Codegen;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Loading;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// A diagnostics line's providers are guarded: one that throws is logged once by name and leaves a note, the others
/// still give their part, and the thread sampler goes on sampling.
/// </summary>
public sealed class GuardedSummariesTests
{
    private const string Thrown = "a pair was added meanwhile";

    [Fact]
    public void A_provider_that_throws_leaves_a_note_and_the_others_give_their_part()
    {
        var output = new StringWriter();
        var summaries = new GuardedSummaries(new LoaderLog(output, null, false));

        string line = string.Join("; ", summaries.Of("first", () => "1 draw"), summaries.Of("quad masks", Throwing), summaries.Of("last", () => null))
            + summaries.Appended("gather", Throwing) + summaries.Appended("batch", () => "; 1 batch");

        Assert.Equal("1 draw; quad masks failed; ; gather failed; 1 batch", line);
        Assert.Contains("quad masks threw", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("gather threw", output.ToString(), StringComparison.Ordinal);
        Assert.Contains(Thrown, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_provider_is_logged_once_however_often_it_throws()
    {
        var output = new StringWriter();
        var summaries = new GuardedSummaries(new LoaderLog(output, null, false));

        Assert.Equal("quad masks failed", summaries.Of("quad masks", Throwing));
        Assert.Equal("quad masks failed", summaries.Of("quad masks", Throwing));
        Assert.False(summaries.Run("quad masks", () => Throwing()));
        Assert.True(summaries.Run("stacks", () => { }));

        Assert.Single(Lines(output), line => line.StartsWith("ERROR", StringComparison.Ordinal));
    }

    [Fact]
    public void The_thread_sampler_logs_its_line_and_goes_on_when_the_counters_throw()
    {
        var output = new StringWriter();
        var sampler = new ThreadSampler(new ImageTable(), new CallTrace(new CodeHeap()), Throwing, false, new LoaderLog(output, null, false));

        sampler.LogCounters(0);
        sampler.LogCounters(1);

        var lines = Lines(output);
        Assert.Single(lines, line => line.StartsWith("ERROR", StringComparison.Ordinal) && line.Contains("sample counters threw", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("[sample] #0", StringComparison.Ordinal) && line.EndsWith("sample counters failed", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("[sample] #1", StringComparison.Ordinal) && line.EndsWith("sample counters failed", StringComparison.Ordinal));
    }

    private static string Throwing()
    {
        throw new InvalidOperationException(Thrown);
    }

    private static string[] Lines(StringWriter output)
    {
        return output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
