// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The most groups in x an indirect dispatch runs as the game asks. D3D12 names 65,535 groups a dimension for a
/// dispatch, but does not look at indirect counts, and the console's are 32 bits: the game's tile lists are dispatches
/// of one group a tile, more than 65,535 of them from a 2560x1440 scene on (67,440 in one list there), and cut to
/// 65,535 the last tiles of the picture never ran. AMD and NVIDIA cards run such a record whole, so there up to 2^20
/// groups (what a dispatch is bounded to anyway) pass; other cards keep 65,535, and a record asking for more than the
/// widest still runs 65,535.
/// <para>
/// The rule and the cards it holds on are those of VIctory-NVIDIA (GPL-3.0-or-later), crates/victory-gpu/src/indirect.rs
/// <c>widest</c> and <c>wide_card</c>, commits 22967b21 and 84eae352, which tested every group of 67,440, 115,200 and
/// 2^20 on an RTX 5090 and on AMD cards.
/// </para>
/// </summary>
internal static class IndirectWidth
{
    /// <summary>D3D12_CS_DISPATCH_MAX_THREAD_GROUPS_PER_DIMENSION (d3d12.h).</summary>
    public const uint Narrow = 65535;

    /// <summary>The groups a dispatch record may ask for in all (<see cref="IndirectClamp"/>).</summary>
    public const uint Wide = 1u << 20;

    /// <summary>The line of the clamp programs that holds the widest x, replaced by <see cref="Apply"/>.</summary>
    public const string Line = "static const uint WidestGroups = 65535u;";

    private const uint AmdVendor = 0x1002;
    private const uint NvidiaVendor = 0x10DE;

    /// <summary>The widest x on a card of PCI vendor <paramref name="vendor"/>.</summary>
    public static uint Widest(uint vendor)
    {
        if (vendor is AmdVendor or NvidiaVendor)
        {
            return Wide;
        }

        return Narrow;
    }

    /// <summary>A clamp program's <paramref name="source"/> with the widest x of the adapter the device was made on.</summary>
    public static string Apply(string source)
    {
        return source.Replace(Line, $"static const uint WidestGroups = {Widest(Pipelines.CompileBudget.VendorId)}u;", StringComparison.Ordinal);
    }
}
