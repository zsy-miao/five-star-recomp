// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// A slot-70 texture view the game made over reserved memory no page of which was mapped, left a null view for now
/// (<see cref="DeferredTextureViews"/>): the descs the game gave, the bytes its texture would span at
/// <see cref="Address"/>, and when it was made (<see cref="Order"/> among the textures registered,
/// <see cref="Present"/>).
/// </summary>
internal sealed class DeferredTextureView(long sequence, long order, long present, ulong bytes, in ResourceDescription resource, in AddressViewDescription view)
{
    /// <summary>The count of deferred views when this one was made, for the log.</summary>
    public long Sequence { get; } = sequence;

    /// <summary>The textures registered before the game made the view (<see cref="GpuTexture.Order"/>): a later one is newer than the view.</summary>
    public long Order { get; } = order;

    /// <summary>The present the game made the view at.</summary>
    public long Present { get; } = present;

    /// <summary>The console GPU address the view reads.</summary>
    public ulong Address => View.Address;

    /// <summary>The bytes the texture of the levels the view reads spans from <see cref="Address"/>.</summary>
    public ulong Bytes { get; } = bytes;

    /// <summary>The resource desc the game gave.</summary>
    public ResourceDescription Resource { get; } = resource;

    /// <summary>The view desc the game gave.</summary>
    public AddressViewDescription View { get; } = view;

    /// <summary>Whether a page under it was mapped since and its handles wait for the next submission.</summary>
    public volatile bool Due;

    /// <summary>The present a page under it was first mapped at while it waited; -1 for none.</summary>
    public long MappedPresent = -1;

    /// <summary>The present a draw last read one of its descriptors at while it was a null view (<c>--trace-views</c>); -1 for none.</summary>
    public long ReadPresent = -1;
}
