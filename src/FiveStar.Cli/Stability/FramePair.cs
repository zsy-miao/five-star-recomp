// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Cli.Stability;

/// <summary>
/// Two compared frames: the blocks that differ by more than the hot threshold, and the block that differs most with
/// its pixel position.
/// </summary>
internal sealed record FramePair(long From, long To, int Hot, double Worst, int WorstX, int WorstY);
