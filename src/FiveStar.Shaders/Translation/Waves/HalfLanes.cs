// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>
/// A wave64 compute program whose reads of other lanes stay inside 32-lane halves (DPP rows, <c>ds_swizzle</c>,
/// <c>v_permlane16</c>/<c>x16</c>, which the ISA confines there) runs exactly in 32-lane hardware waves instead of its
/// group-wave or superstep form: it is pinned to 32 lanes and its threads are numbered again (VW_HALF_LANES in
/// rdna_prelude.hlsli) so that hardware wave k holds console lanes 32k .. 32k+31 of the group, each lane at its console
/// lane's place, and every lane read is a hardware one. What a half cannot see of the other one (ballots, "any lane",
/// first lanes, groupshared memory between barriers) is what the window analysis in its compute form checks; a program
/// it passes gives console results in halves. After VIctory-Drumroll's rule for compute programs on 32-lane hosts
/// (GPL-3.0, crates/victory-shader/src/emit/lower.rs at b3e7d82; facts and the rule, not code).
/// </summary>
internal static class HalfLanes
{
    private const int Half = 32;

    // Per thread: a comparison turns it off for its own translations only, while other tests translate beside it.
    [ThreadStatic]
    private static bool _disabled;

    /// <summary>Off for comparisons, on this thread: the program keeps its 64-lane pin and the forms that go with it.</summary>
    public static bool Disabled
    {
        get => _disabled;
        set => _disabled = value;
    }

    /// <summary>
    /// Whether a wave64 compute program whose group holds more than one half runs in halves: it reads other lanes by
    /// number (otherwise it needs no pin), each read stays inside an aligned group of 32 lanes
    /// (<paramref name="laneReach"/>), the window analysis passes (<paramref name="windows"/> null) and the group is
    /// whole halves.
    /// </summary>
    public static bool Apply(string? windows, int laneReach, int groupThreads, bool readsLanes)
    {
        return !Disabled && readsLanes && windows is null && laneReach <= Half && groupThreads > Half && groupThreads % Half == 0;
    }
}
