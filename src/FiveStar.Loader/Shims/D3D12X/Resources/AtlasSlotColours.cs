// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using Vortice.Direct3D12;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// <c>--watch-address texture:WxH:71:slots</c>: an upload buffer of BC1 tiles, one per slot of a 22x22 atlas of
/// 264x264 tiles (the ped decoration atlas, 5808x5808), each of one RGB565 colour that names its slot: red
/// <see cref="RedBase"/> + column, green <see cref="GreenBase"/> + 2 x row, blue full. A game copy into slot (x, y) copies
/// that tile instead (<see cref="AddressWatch.SlotColours"/>), so an albedo texel the atlas feeds reads back as its slot:
/// column = (R &gt;&gt; 3) - 4, row = ((G &gt;&gt; 2) - 8) / 2. Debug only.
/// </summary>
internal static unsafe class AtlasSlotColours
{
    /// <summary>A slot's side in texels and in BC1 blocks.</summary>
    public const uint SlotTexels = 264;
    private const uint SlotBlocks = SlotTexels / 4;

    /// <summary>Slots per atlas side.</summary>
    public const uint Slots = 22;

    public const uint RedBase = 4;
    public const uint GreenBase = 8;
    private const uint BlueFull = 31;

    /// <summary>Green steps by two per row; an 8-bit red keeps 5 bits, an 8-bit green 6.</summary>
    private const uint GreenStep = 2;
    private const int RedDrop = 3;
    private const int GreenDrop = 2;
    private const int RedShift = 11;
    private const int GreenShift = 5;
    private const int SecondColourShift = 16;

    private const int BlockBytes = 8;
    private const uint RowPitch = 768;
    private const ulong TileBytes = RowPitch * SlotBlocks;
    private const int Bc1Format = 71;

    /// <summary>D3D12_PLACED_SUBRESOURCE_FOOTPRINT fields within a copy location (format, width, height, depth, pitch).</summary>
    private const int FootprintFormat = 24;
    private const int FootprintWidth = 28;
    private const int FootprintHeight = 32;
    private const int FootprintDepth = 36;
    private const int FootprintPitch = 40;

    private static readonly Lock Gate = new();
    private static ID3D12Resource? _buffer;

    /// <summary>The RGB565 colour of the slot a copy to texel (<paramref name="x"/>, <paramref name="y"/>) lands in.</summary>
    public static ushort Colour(uint x, uint y)
    {
        uint column = Math.Min(x / SlotTexels, Slots - 1);
        uint row = Math.Min(y / SlotTexels, Slots - 1);

        return (ushort)(((RedBase + column) << RedShift) | ((GreenBase + (GreenStep * row)) << GreenShift) | BlueFull);
    }

    /// <summary>The slot (column, row) an RGB8 texel of a <see cref="Colour"/> tile names.</summary>
    public static (int Column, int Row) Slot(byte red, byte green)
    {
        return ((red >> RedDrop) - (int)RedBase, ((green >> GreenDrop) - (int)GreenBase) / (int)GreenStep);
    }

    /// <summary>
    /// The copy source for the slot at (<paramref name="x"/>, <paramref name="y"/>): a footprint of the tile buffer
    /// (made on the first call on <paramref name="device"/>); false when the buffer could not be made.
    /// </summary>
    public static bool Source(nint device, uint x, uint y, Present.TextureCopyLocation* location)
    {
        var buffer = Buffer(device);

        if (buffer is null)
        {
            return false;
        }

        uint column = Math.Min(x / SlotTexels, Slots - 1);
        uint row = Math.Min(y / SlotTexels, Slots - 1);
        *location = default;
        location->Resource = buffer.NativePointer;
        location->Type = Present.TextureCopyLocation.FootprintType;
        location->FootprintOffset = ((row * Slots) + column) * TileBytes;

        byte* footprint = (byte*)location;
        *(int*)(footprint + FootprintFormat) = Bc1Format;
        *(uint*)(footprint + FootprintWidth) = SlotTexels;
        *(uint*)(footprint + FootprintHeight) = SlotTexels;
        *(uint*)(footprint + FootprintDepth) = 1;
        *(uint*)(footprint + FootprintPitch) = RowPitch;

        return true;
    }

    private static ID3D12Resource? Buffer(nint device)
    {
        lock (Gate)
        {
            if (_buffer is not null || device == 0)
            {
                return _buffer;
            }

            System.Runtime.InteropServices.Marshal.AddRef(device);
            using var desktop = new ID3D12Device(device);
            ulong bytes = TileBytes * Slots * Slots;

            var buffer = desktop.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(bytes), Vortice.Direct3D12.ResourceStates.GenericRead);
            void* data;
            buffer.Map(0, null, &data).CheckError();
            Fill((byte*)data);
            buffer.Unmap(0);
            _buffer = buffer;

            return _buffer;
        }
    }

    /// <summary>Every slot's tile: BC1 blocks whose two endpoints are the slot's colour and whose indices are all 0.</summary>
    internal static void Fill(byte* data)
    {
        for (uint row = 0; row < Slots; row++)
        {
            for (uint column = 0; column < Slots; column++)
            {
                uint colour = Colour(column * SlotTexels, row * SlotTexels);
                ulong block = colour | (colour << SecondColourShift);
                byte* tile = data + (((row * Slots) + column) * TileBytes);

                for (uint blockRow = 0; blockRow < SlotBlocks; blockRow++)
                {
                    var blocks = (ulong*)(tile + (blockRow * RowPitch));

                    for (uint i = 0; i < SlotBlocks; i++)
                    {
                        blocks[i] = block;
                    }
                }
            }
        }
    }
}
