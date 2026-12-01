// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;

namespace FiveStar.Shaders.Translation.Core;

/// <summary>
/// f32 to f16 with the console's rounding (to nearest even) by f32 arithmetic instead of the runtime's integer
/// <c>f32tof16_rne</c>, for compute programs with packed f16 arithmetic (<c>v_pk_*_f16</c>), which convert twice per
/// instruction: <c>compute_graph_ops~CS_MatMulAlignedOperation</c> does it 208 times in its inner loop, and the integer
/// conversion was 0.29 of the 0.38 ms a dispatch took on an RTX 4090. The helper adds 2^13 times the value's binade
/// (the half's subnormal binade at least) to the magnitude and takes it off again. An f32 has 24 significant bits and
/// a half 11, so that addition rounds at the half's last place, and it rounds to nearest even as IEEE addition does;
/// the difference is exact. The bits of what is left are then the half's, with nothing to round: no rounding mode of a
/// hardware conversion is involved. Sign, overflow to infinity and NaN are picked as in the integer form.
/// <c>f32tof16_even</c> equals <c>f32tof16_rne</c> for all 2^32 inputs (HalfRoundingTests). The helper is written into
/// the program, not the runtime header, so no other program's source changes.
/// </summary>
internal static partial class EvenHalf
{
    /// <summary>The helper's name.</summary>
    public const string Name = "f32tof16_even";

    /// <summary>The helper, as written into a program after the runtime header.</summary>
    public const string Helper = """
        // f32 to f16, to nearest even, by f32 arithmetic (Core.EvenHalf): the addition rounds at the half's last place.
        uint f32tof16_even(float f) {
            uint u = asuint(f); uint s = (u >> 16) & 0x8000u; uint a = u & 0x7fffffffu;
            precise float m = asfloat(max(a & 0x7f800000u, 0x38800000u) + 0x06800000u);
            precise float r = (asfloat(a) + m) - m;
            uint b = asuint(r);
            uint h = b < 0x38800000u ? (uint)(r * 16777216.0) : (b - 0x38000000u) >> 13;
            return s | (a > 0x7f800000u ? 0x7e00u : a >= 0x477ff000u ? 0x7c00u : h);
        }

        """;

    private const string Include = "#include \"rdna_prelude.hlsli\"\n";
    private const string Integer = "f32tof16_rne(";

    // Per thread: a comparison turns it off for its own translations only, while other tests translate beside it.
    [ThreadStatic]
    private static bool _disabled;

    /// <summary>Off for comparisons, on this thread: programs keep the runtime's integer conversion.</summary>
    public static bool Disabled
    {
        get => _disabled;
        set => _disabled = value;
    }

    /// <summary>Whether a program takes the helper: a compute program with packed f16 arithmetic.</summary>
    public static bool Applies(TranslationState state)
    {
        return !Disabled && state.Stage == ShaderStage.Compute && state.Instructions.Any(instruction => PackedHalfPattern().IsMatch(instruction.Mnemonic));
    }

    /// <summary>The program with its conversions through the helper, written after the runtime header.</summary>
    public static string Apply(string text)
    {
        var at = text.IndexOf(Include, StringComparison.Ordinal);

        if (at < 0 || !text.Contains(Integer, StringComparison.Ordinal))
        {
            return text;
        }

        var body = at + Include.Length;

        return text[..body] + Helper + text[body..].Replace(Integer, Name + "(", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^v_pk_\w+_f16$")]
    private static partial Regex PackedHalfPattern();
}
