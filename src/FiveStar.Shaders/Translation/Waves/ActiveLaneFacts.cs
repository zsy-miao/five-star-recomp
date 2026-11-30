// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>
/// The window analysis's finer facts (ValueFact.ActiveExact: values the console's on the active lanes; <c>(c ? a : b)</c>
/// and <c>lane_bit</c> of a uniform mask's ballot taken apart; an any-lane branch exchanged once the exchanges before it
/// make its mask exact): off for the differential tests' other side, which is the analysis as it was before them.
/// </summary>
internal static class ActiveLaneFacts
{
    private static readonly AsyncLocal<bool> Off = new();

    /// <summary>Whether translations on this flow use the analysis without these facts.</summary>
    internal static bool Disabled
    {
        get => Off.Value;
        set => Off.Value = value;
    }
}
