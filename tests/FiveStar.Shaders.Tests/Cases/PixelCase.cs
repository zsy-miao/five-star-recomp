// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Tests.Warp;

namespace FiveStar.Shaders.Tests.Cases;

/// <summary>
/// A pixel-shader case on an 8x8 target. Results are v20.. exported to mrt0.. (as uint4, bit-exact); a raw program
/// holds <c>{EXPORT}</c> where the final export goes and its own s_endpgm. <see cref="Expect"/> returns the expected
/// v20.. of a pixel, or null when the pixel must be discarded.
/// </summary>
public sealed record PixelCase(string Name, string Program, int Outputs, Func<PixelContext, Expected[]?> Expect)
{
    public const int Size = 8;

    public Bindings Bindings { get; init; } = new();

    public bool Raw { get; init; }

    /// <summary>The console wave the program is assembled and translated for.</summary>
    public int WaveSize { get; init; } = 32;

    /// <summary>No output signature: float SV_Target into R32G32B32A32_FLOAT.</summary>
    public bool FloatTargets { get; init; }

    /// <summary>Drawn with the half-coverage triangle (x + y &lt;= 6) instead of the fullscreen one.</summary>
    public bool HalfCoverage { get; init; }

    /// <summary>
    /// Drawn with the corner triangle (x + y &lt;= 2): three quads, which a GPU with 32-lane waves shades as one
    /// part-full wave (lanes without a pixel are not launched).
    /// </summary>
    public bool CornerCoverage { get; init; }

    /// <summary>The largest x + y of a covered pixel; null for the fullscreen triangle.</summary>
    public int? CoveredSum
    {
        get
        {
            if (CornerCoverage)
            {
                return 2;
            }

            if (HalfCoverage)
            {
                return 6;
            }

            return null;
        }
    }

    /// <summary>
    /// DB_SHADER_CONTROL of the program (a pixel block with the default input layout: persp_center, pos_x..pos_w); the
    /// draw then has a depth buffer (<see cref="Warp.Framebuffer.Depth"/>). Null: no pixel block, no depth.
    /// </summary>
    public uint? DbShaderControl { get; init; }

    /// <summary>Translated with typed image views (TranslationOptions.TypedImageViews).</summary>
    public bool TypedViews { get; init; }

    /// <summary>
    /// The 32-bit form of render target 0's export (ExportPatches): the program's export sequence starts at its first
    /// <c>s_nop</c>, and these words go over it as the console's driver patches it; null for none.
    /// </summary>
    public uint[]? ExportPatch { get; init; }

    /// <summary>A case whose expected values are the same for every pixel.</summary>
    public static PixelCase Uniform(string name, string program, Expected[] expected, params uint[] user)
    {
        return new PixelCase(name, program, expected.Length, _ => expected) { Bindings = new Bindings { UserSgprs = user } };
    }

    public int Targets => (Outputs + 3) / 4;
}
