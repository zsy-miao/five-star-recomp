// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.D3D12X.Resources;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>`--watch-address`: the blocks of the watched bytes are counted as pure magenta BC1, zero, or other.</summary>
public sealed unsafe class AddressWatchTests
{
    [Fact]
    public void Magenta_zero_and_other_blocks_are_told_apart()
    {
        ulong[] blocks = [0xFFFFFFFF_F81FF81FUL, 0UL, 0x00000000_F81FF81FUL, 0xAAAAAAAA_FFFF0000UL];

        fixed (ulong* data = blocks)
        {
            var (magenta, zero, other) = AddressWatch.Count((byte*)data, (ulong)(blocks.Length * sizeof(ulong)));

            Assert.Equal(2, magenta);
            Assert.Equal(1, zero);
            Assert.Equal(1, other);
        }
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(21u * 264, 0u)]
    [InlineData(5u * 264, 17u * 264)]
    [InlineData(21u * 264, 21u * 264)]
    public void A_slot_colour_reads_back_as_its_slot_from_the_albedo(uint x, uint y)
    {
        ushort colour = AtlasSlotColours.Colour(x, y);
        int red = colour >> 11;
        int green = (colour >> 5) & 0x3F;
        byte red8 = (byte)((red << 3) | (red >> 2));
        byte green8 = (byte)((green << 2) | (green >> 4));

        Assert.Equal(((int)(x / 264), (int)(y / 264)), AtlasSlotColours.Slot(red8, green8));
        Assert.Equal(31, colour & 0x1F);
    }

    [Fact]
    public void Every_slot_tile_is_one_colour_and_distinct()
    {
        byte[] data = new byte[768 * 66 * 22 * 22];
        var seen = new HashSet<ulong>();

        fixed (byte* bytes = data)
        {
            AtlasSlotColours.Fill(bytes);

            for (int tile = 0; tile < 22 * 22; tile++)
            {
                ulong first = *(ulong*)(bytes + (tile * 768 * 66));
                ulong last = *(ulong*)(bytes + (tile * 768 * 66) + (65 * 768) + (65 * 8));
                Assert.Equal(first, last);
                Assert.True(seen.Add(first));
            }
        }

        try
        {
            AddressWatch.Configure("texture:5808x5808:71:slots");
            Assert.True(AddressWatch.SlotColours);
            Assert.False(AddressWatch.DropCopies);
        }
        finally
        {
            AddressWatch.Shape = null;
            AddressWatch.SlotColours = false;
        }
    }

    [Fact]
    public void A_texture_shape_ending_in_drop_leaves_the_copies_into_those_textures_out()
    {
        try
        {
            AddressWatch.Configure("texture:5808x5808:71:drop");
            Assert.Equal((5808u, 5808u, 71), AddressWatch.Shape);
            Assert.True(AddressWatch.DropCopies);

            AddressWatch.Configure("texture:5808x5808:71");
            Assert.False(AddressWatch.DropCopies);
        }
        finally
        {
            AddressWatch.Shape = null;
            AddressWatch.DropCopies = false;
        }
    }
}
