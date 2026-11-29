// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary><c>--address-uavs</c>: what device slot 71 does (<see cref="XboxAddressUnorderedViews"/>).</summary>
internal enum AddressViewMode
{
    /// <summary>The view is written over the desktop buffer at the address (default).</summary>
    Bound,

    /// <summary>Every view is a null view: the handle no longer keeps an older view, and nothing is written through it.</summary>
    Null,

    /// <summary>The call does nothing, as while the slot was unbound.</summary>
    Off,
}
