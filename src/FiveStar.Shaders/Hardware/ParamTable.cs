// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Shaders.Hardware;

/// <summary>
/// The parameter table of a vertex or NGG (mesh) program (0x1DC, 32 entries of 6 bytes before the export count at 0x29C):
/// entry k is {type, output signature register, k, packing}. Type 6 is a parameter, type 7 a system value also exported
/// as one (SV_ClipDistance0 of MS_VS_TransformLit as param0). A register packed into another parameter's high f16
/// halves has no entry of its own, so the registers later parameters write are not the N-th ones.
/// </summary>
internal static class ParamTable
{
    private const int Start = 0x1DC;
    private const int End = 0x29C;
    private const int EntrySize = 6;
    private const int RegisterField = 1;
    private const int SlotField = 2;

    /// <summary>The output register of each parameter in export order; null without a table or with one out of order.</summary>
    public static IReadOnlyList<int>? Decode(ReadOnlySpan<byte> program)
    {
        if (program.Length < End)
        {
            return null;
        }

        var registers = new List<int>();

        for (var at = Start; at + EntrySize <= End; at += EntrySize)
        {
            if (program[at] == 0)
            {
                break;
            }

            if (program[at + SlotField] != registers.Count)
            {
                return null;
            }

            registers.Add(program[at + RegisterField]);
        }

        if (registers.Count == 0)
        {
            return null;
        }

        return registers;
    }
}
