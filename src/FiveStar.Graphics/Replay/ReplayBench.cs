// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Graphics.Replay;

/// <summary>
/// One row of <c>fivestar shader replay --bench</c>: the captured dispatch <paramref name="Repeat"/> times in one list,
/// with <paramref name="Barriers"/> UAV barriers after each dispatch, the heaps, root signature, user data, table and
/// pipeline set again before each copy (<paramref name="Rebind"/>) and a timestamp after each copy (<paramref name="StampEach"/>).
/// </summary>
public sealed record ReplayBench(string Name, int Repeat, int Barriers, bool Rebind, bool StampEach);
