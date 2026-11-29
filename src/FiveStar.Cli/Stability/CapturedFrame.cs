// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Cli.Stability;

/// <summary>A captured present: its number and its PNG file.</summary>
internal sealed record CapturedFrame(long Present, string Path);
