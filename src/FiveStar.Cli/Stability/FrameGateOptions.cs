// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Cli.Stability;

/// <summary>How <see cref="FrameGate"/> compares the frames of a capture folder.</summary>
/// <param name="Block">The block size in pixels.</param>
/// <param name="Hot">A block is hot above this mean absolute difference per colour channel.</param>
/// <param name="MaxHot">Hot blocks a pair of consecutive frames may have.</param>
/// <param name="MaxOneFrame">The most a block may differ from both its neighbour frames beyond what those differ from each other.</param>
/// <param name="MaxHotMoving">Hot blocks a frame may have against its baseline frame.</param>
/// <param name="Skip">Frames left out at the start of a run compared frame to frame.</param>
/// <param name="ShortestRun">The shortest run of consecutive presents that is compared.</param>
/// <param name="Window">Baseline frames tried on each side of a frame's own place.</param>
/// <param name="Moving">The runs (1 is the first) whose scene moves; null: every run when there is a baseline, else none.</param>
/// <param name="EachPair">Whether every compared pair is printed.</param>
internal sealed record FrameGateOptions(int Block, double Hot, int MaxHot, double MaxOneFrame, int MaxHotMoving, int Skip, int ShortestRun, int Window, IReadOnlySet<int>? Moving, bool EachPair);
