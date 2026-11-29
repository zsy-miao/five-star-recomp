// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>How a device slot 71 call ended (<see cref="XboxAddressUnorderedViews"/>).</summary>
internal enum AddressViewOutcome
{
    /// <summary>Written over the desktop buffer; the record carries the console address.</summary>
    Based,

    /// <summary>Written over the desktop buffer; the record keeps the heap index.</summary>
    Indexed,

    /// <summary>No view desc: nothing written.</summary>
    NoDescription,

    /// <summary>The handle lies in no heap placed in title memory: nothing written.</summary>
    UnknownHeap,

    /// <summary>Not a buffer view: null view.</summary>
    NotBuffer,

    /// <summary>The game's desc has no elements: null view.</summary>
    NoElements,

    /// <summary>No desktop buffer holds the address, or the view cannot be described in it: null view.</summary>
    NoBuffer,

    /// <summary>The desktop buffer takes no UAV (memory the console GPU may not write): null view.</summary>
    NotWritable,

    /// <summary>Nothing of the view is left inside the buffer: null view.</summary>
    ClippedAway,

    /// <summary>The fitted view ends past the desktop buffer: null view.</summary>
    PastBuffer,

    /// <summary>No raw view over its bytes for a record that keeps the heap index: null view.</summary>
    NoRawView,

    /// <summary><c>--address-uavs null</c>: null view.</summary>
    Nulled,

    /// <summary><c>--address-uavs off</c>: nothing written.</summary>
    Off,

    Count,
}
