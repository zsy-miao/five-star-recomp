// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Containers;
using FiveStar.Shaders.Hardware;

namespace FiveStar.Shaders.Translation.Stages;

/// <summary>
/// Which input a pixel program's attrN is. The console numbers the attributes a pixel program reads from 0, skipping
/// the input registers it does not read; the FSSM interpolant table names each one's signature register (entry word a:
/// attribute index in bits 24-31, register in bits 8-15). PS_ShadowRenderNoMisc reads TEXCOORD1 and TEXCOORD2 as attr0
/// and attr1 and not TEXCOORD0; taken as the N-th input register, attr0 read TEXCOORD0's two components. The result is
/// the position of that register among the non-system input registers (<see cref="SignatureLayout.Registers"/>), the
/// index PSIn and attrN are declared by; without a table entry for the attribute, N itself.
/// </summary>
internal static class PixelAttributes
{
    private const int IndexShift = 24;
    private const int RegisterShift = 8;
    private const uint ByteMask = 0xFF;

    public static int InputIndex(ShaderConfig config, ShaderSignatures signatures, int attribute)
    {
        var table = config.Pixel?.InterpolantTable;

        if (table is null)
        {
            return attribute;
        }

        foreach (var (first, _) in table)
        {
            if ((first >> IndexShift) != attribute)
            {
                continue;
            }

            var register = (int)((first >> RegisterShift) & ByteMask);
            var registers = SignatureLayout.Registers(signatures.Inputs, SignatureLayout.PixelSystemInputs);
            var index = registers.FindIndex(group => group[0].Register == register);

            if (index >= 0)
            {
                return index;
            }

            return attribute;
        }

        return attribute;
    }
}
