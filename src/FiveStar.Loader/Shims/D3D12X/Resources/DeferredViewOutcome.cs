// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>What became of a deferred view when its descriptor was to be written (<see cref="DeferredViewWrites"/>).</summary>
internal enum DeferredViewOutcome
{
    /// <summary>The descriptor holds a view of its texture now.</summary>
    Written,

    /// <summary>No page of its memory is mapped any more and the budget still refuses its texture: it keeps waiting.</summary>
    Waiting,

    /// <summary>Another texture took its address since the game made it, or no texture can be made of it: left null.</summary>
    Dropped,
}
