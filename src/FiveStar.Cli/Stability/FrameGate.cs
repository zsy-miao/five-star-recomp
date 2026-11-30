// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace FiveStar.Cli.Stability;

/// <summary>
/// The frame part of the stability gate: every run of consecutive presents in a capture folder is compared frame to
/// frame, or, when its scene moves, with the same run of a baseline folder (<see cref="FrameMetric"/>). A compared pair
/// with more hot blocks than allowed fails. A moving run without a baseline is not checked.
/// </summary>
internal sealed class FrameGate
{
    private readonly FrameGateOptions _options;
    private readonly FrameMetric _metric;
    private readonly TextWriter _output;

    public FrameGate(FrameGateOptions options, FrameMask mask, TextWriter output)
    {
        _options = options;
        _metric = new FrameMetric(options.Block, options.Hot, mask);
        _output = output;
    }

    /// <summary>Whether the runs of <paramref name="folder"/> pass; <paramref name="baseline"/> is the folder moving runs are compared with, or null.</summary>
    public bool Check(string folder, string? baseline)
    {
        var runs = CapturedFrames.Runs(folder, _options.ShortestRun);
        IReadOnlyList<IReadOnlyList<CapturedFrame>> others = [];
        bool pass = true;

        if (baseline is not null)
        {
            others = CapturedFrames.Runs(baseline, _options.ShortestRun);
        }

        if (runs.Count == 0)
        {
            _output.WriteLine($"I10 frames: no run of {_options.ShortestRun} consecutive presents in {folder}, not checked");
        }

        for (int i = 0; i < runs.Count; i++)
        {
            pass &= CheckRun(runs[i], i, others, baseline);
        }

        return pass;
    }

    private bool CheckRun(IReadOnlyList<CapturedFrame> run, int index, IReadOnlyList<IReadOnlyList<CapturedFrame>> others, string? baseline)
    {
        string range = string.Create(CultureInfo.InvariantCulture, $"run {index + 1}, presents {run[0].Present}-{run[^1].Present}");
        bool moving = _options.Moving?.Contains(index + 1) ?? baseline is not null;

        if (!moving)
        {
            bool still = Report(range, _metric.Consecutive(run, _options.Skip), _options.MaxHot, "compared frame to frame");
            bool steady = ReportOneFrame(range, _metric.OneFrame(run, _options.Skip));

            return still && steady;
        }

        if (baseline is null)
        {
            _output.WriteLine($"I10 frames: {range}: a moving scene and no baseline, not checked");

            return true;
        }

        if (index >= others.Count)
        {
            _output.WriteLine($"FAIL I10 frames: {range}: the baseline {baseline} has {others.Count} runs");

            return false;
        }

        return Report(range, _metric.Against(run, others[index], _options.Window), _options.MaxHotMoving, "compared with the baseline");
    }

    /// <summary>
    /// The line of what showed for one frame only in a run; false when a block of a frame differs from both its
    /// neighbours by more than the options allow.
    /// </summary>
    private bool ReportOneFrame(string range, IReadOnlyList<FramePair> frames)
    {
        if (frames.Count == 0)
        {
            return true;
        }

        if (_options.EachPair)
        {
            foreach (var frame in frames)
            {
                _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {frame.To} alone: {frame.Hot} hot blocks, worst {frame.Worst:F1} at x{frame.WorstX} y{frame.WorstY}"));
            }
        }

        var worst = frames.MaxBy(frame => frame.Worst)!;
        int over = frames.Count(frame => frame.Worst > _options.MaxOneFrame);
        string verdict = over == 0 ? "PASS" : "FAIL";

        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{verdict} I10 one frame only: {range}: {frames.Count} frames against both neighbours, worst block {worst.Worst:F1} (present {worst.To} at x{worst.WorstX} y{worst.WorstY}; {_options.MaxOneFrame} allowed), {over} frames over"));

        return over == 0;
    }

    /// <summary>One run's line (and its pairs); false when a pair has more than <paramref name="allowed"/> hot blocks.</summary>
    private bool Report(string range, IReadOnlyList<FramePair> pairs, int allowed, string how)
    {
        if (pairs.Count == 0)
        {
            _output.WriteLine($"I10 frames: {range}: nothing compared");

            return true;
        }

        if (_options.EachPair)
        {
            foreach (var pair in pairs)
            {
                _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {pair.From}->{pair.To}: {pair.Hot} hot blocks, worst {pair.Worst:F1} at x{pair.WorstX} y{pair.WorstY}"));
            }
        }

        var most = pairs.MaxBy(pair => pair.Hot)!;
        var worst = pairs.MaxBy(pair => pair.Worst)!;
        int over = pairs.Count(pair => pair.Hot > allowed);
        string verdict = over == 0 ? "PASS" : "FAIL";

        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{verdict} I10 frames: {range}: {pairs.Count} {how}, most hot blocks {most.Hot} ({most.From}->{most.To}; hot above {_options.Hot}, {allowed} allowed), {over} pairs over, worst block {worst.Worst:F1} ({worst.From}->{worst.To} at x{worst.WorstX} y{worst.WorstY})"));

        return over == 0;
    }
}
