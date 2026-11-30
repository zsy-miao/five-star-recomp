// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Formats.Images;

namespace FiveStar.Cli.Stability;

/// <summary>
/// The frame metric of the stability gate (invariant I10): frames are compared in square blocks by their mean absolute
/// difference per colour channel (<see cref="FrameDifference"/>), and a block above the hot threshold counts. A run of
/// consecutive presents of a still scene is compared frame to frame; a scene that moves is compared with the same
/// frames of a baseline run.
/// </summary>
internal sealed class FrameMetric
{
    /// <summary>A frame held against both neighbours needs the one before it and the one after it.</summary>
    private const int Neighbours = 2;

    private readonly int _block;
    private readonly double _hot;
    private readonly FrameMask _mask;

    public FrameMetric(int block, double hot, FrameMask mask)
    {
        _block = block;
        _hot = hot;
        _mask = mask;
    }

    /// <summary>Each frame of <paramref name="run"/> against the one before it, from the frame at <paramref name="skip"/> on.</summary>
    public IReadOnlyList<FramePair> Consecutive(IReadOnlyList<CapturedFrame> run, int skip)
    {
        var pairs = new List<FramePair>();
        RgbaImage? previous = null;

        for (int i = skip; i < run.Count; i++)
        {
            var current = PngReader.Read(run[i].Path);

            if (previous is not null)
            {
                pairs.Add(Compare(run[i - 1].Present, previous, run[i].Present, current));
            }

            previous = current;
        }

        return pairs;
    }

    /// <summary>
    /// What shows for one frame only: for each frame of <paramref name="run"/> between two others, from the frame after
    /// <paramref name="skip"/> on, how much each block differs from both its neighbours beyond what the neighbours
    /// differ from each other (the smaller of the two differences, less the neighbours' own). Motion carries on, so it
    /// scores near 0; a band or a spike that is there for one present scores its full difference. The mask does not
    /// apply: it leaves out what moves, and what moves on scores low here, while a block that drops out for one present
    /// inside a moving part is as much a fault. From and To are the frame itself.
    /// </summary>
    public IReadOnlyList<FramePair> OneFrame(IReadOnlyList<CapturedFrame> run, int skip)
    {
        var flashes = new List<FramePair>();

        if (run.Count - skip <= Neighbours)
        {
            return flashes;
        }

        var before = PngReader.Read(run[skip].Path);
        var frame = PngReader.Read(run[skip + 1].Path);
        double[] fromBefore = FrameDifference.Blocks(before, frame, _block);

        for (int i = skip + Neighbours; i < run.Count; i++)
        {
            var after = PngReader.Read(run[i].Path);
            double[] toAfter = FrameDifference.Blocks(frame, after, _block);
            double[] around = FrameDifference.Blocks(before, after, _block);
            double[] flash = new double[around.Length];

            for (int block = 0; block < flash.Length; block++)
            {
                flash[block] = Math.Max(0, Math.Min(fromBefore[block], toAfter[block]) - around[block]);
            }

            long present = run[i - 1].Present;
            flashes.Add(Summarize(present, present, flash, frame.Width / _block, FrameMask.None));
            (before, frame, fromBefore) = (frame, after, toAfter);
        }

        return flashes;
    }

    /// <summary>
    /// Each frame of <paramref name="run"/> against the frame of <paramref name="baseline"/> at the same place in its
    /// run, or the one within <paramref name="window"/> places of it that differs least: two boots do not reach a
    /// moving scene at the same present.
    /// </summary>
    public IReadOnlyList<FramePair> Against(IReadOnlyList<CapturedFrame> run, IReadOnlyList<CapturedFrame> baseline, int window)
    {
        var pairs = new List<FramePair>();
        var loaded = new Dictionary<int, RgbaImage>();

        for (int i = 0; i < run.Count; i++)
        {
            var current = PngReader.Read(run[i].Path);
            FramePair? best = null;
            loaded.Remove(i - window - 1);

            for (int j = Math.Max(0, i - window); j <= Math.Min(baseline.Count - 1, i + window); j++)
            {
                if (!loaded.TryGetValue(j, out var other))
                {
                    other = PngReader.Read(baseline[j].Path);
                    loaded[j] = other;
                }

                var pair = Compare(baseline[j].Present, other, run[i].Present, current);

                if (best is null || pair.Hot < best.Hot)
                {
                    best = pair;
                }
            }

            if (best is not null)
            {
                pairs.Add(best);
            }
        }

        return pairs;
    }

    private FramePair Compare(long from, RgbaImage first, long to, RgbaImage second)
    {
        return Summarize(from, to, FrameDifference.Blocks(first, second, _block), first.Width / _block, _mask);
    }

    /// <summary>The hot blocks and the worst block among <paramref name="blocks"/>, those <paramref name="mask"/> covers left out.</summary>
    private FramePair Summarize(long from, long to, double[] blocks, int columns, FrameMask mask)
    {
        int hot = 0;
        int worst = -1;

        for (int i = 0; i < blocks.Length; i++)
        {
            if (mask.Covers(i % columns * _block, i / columns * _block, _block))
            {
                continue;
            }

            if (blocks[i] > _hot)
            {
                hot++;
            }

            if (worst < 0 || blocks[i] > blocks[worst])
            {
                worst = i;
            }
        }

        if (worst < 0)
        {
            return new FramePair(from, to, 0, 0, 0, 0);
        }

        return new FramePair(from, to, hot, blocks[worst], worst % columns * _block, worst / columns * _block);
    }
}
