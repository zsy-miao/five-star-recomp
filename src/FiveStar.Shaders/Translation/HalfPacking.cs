// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text.RegularExpressions;

namespace FiveStar.Shaders.Translation;

/// <summary>
/// The f16 halves of a pixel shader's inputs taken packed, as the console hands them over: a parameter's
/// <c>ATTRLO</c>/<c>ATTRHI</c> pair (two interpolated floats per channel) becomes one <c>nointerpolation uint</c> input
/// <c>ATTRPK</c> holding the two halves of each channel, interpolated in the pixel shader from its three vertices with
/// <c>SV_Barycentrics</c> (perspective-correct, as the halves were). Half the output scalars of each parameter, for a
/// mesh program linked to such a pixel shader whose outputs pass the 32 KB of its 128 vertices
/// (<see cref="StageLinker.TrimInputs"/>).
/// </summary>
internal static partial class HalfPacking
{
    /// <summary>The semantic of a packed parameter.</summary>
    public const string PackedSemantic = "ATTRPK";

    // D3D12 mesh output limit and the translator's group size: 128 vertices and 128 primitives (one cull scalar each).
    private const int OutputBytes = 32768;
    private const int GroupOutputs = 128;
    private const int ScalarBytes = 4;
    private const int PositionScalars = 4;
    private const int PrimitiveScalars = 1;
    private const int InputRegisters = 32;
    private const int PositionRegister = 1;
    private const int TriangleVertices = 3;
    private const string Components = "xyzw";
    private const string Barycentrics = "vw_bary";
    private const string EntryBarycentrics = "float3 in_bary : SV_Barycentrics";

    /// <summary>
    /// The pixel HLSL with its halves packed when a mesh program exporting its inputs (and the position) would pass
    /// the mesh output limit; as it is otherwise, so a pair that fits keeps the hardware's interpolation.
    /// </summary>
    public static string ApplyOverBudget(string pixelHlsl)
    {
        var input = PixelInputPattern().Match(pixelHlsl);

        if (!input.Success)
        {
            return pixelHlsl;
        }

        var scalars = PositionScalars + MemberPattern().Matches(input.Groups["members"].Value)
            .Where(member => !member.Groups["semantic"].Value.StartsWith("SV_", StringComparison.OrdinalIgnoreCase))
            .Sum(Scalars);

        if (((scalars * GroupOutputs) + (PrimitiveScalars * GroupOutputs)) * ScalarBytes <= OutputBytes)
        {
            return pixelHlsl;
        }

        return Apply(pixelHlsl);
    }

    /// <summary>
    /// The pixel HLSL with its halves packed when its inputs, one register each, and the position pass D3D12's 32
    /// input registers: dxc cannot place them (PS_PedTextured_Eight_Decals reads nine params and the halves of
    /// thirteen); as it is otherwise.
    /// </summary>
    public static string ApplyOverRegisters(string pixelHlsl)
    {
        var input = PixelInputPattern().Match(pixelHlsl);

        if (!input.Success)
        {
            return pixelHlsl;
        }

        var registers = PositionRegister + MemberPattern().Matches(input.Groups["members"].Value)
            .Count(member => !member.Groups["semantic"].Value.StartsWith("SV_", StringComparison.OrdinalIgnoreCase));

        if (registers <= InputRegisters)
        {
            return pixelHlsl;
        }

        return Apply(pixelHlsl);
    }

    /// <summary>The pixel HLSL with every half pair it reads packed.</summary>
    public static string Apply(string pixelHlsl)
    {
        var input = PixelInputPattern().Match(pixelHlsl);

        if (!input.Success)
        {
            return pixelHlsl;
        }

        var halves = HalfPattern().Matches(input.Groups["members"].Value).ToList();

        if (halves.Count == 0)
        {
            return pixelHlsl;
        }

        var widths = halves.GroupBy(half => half.Groups["register"].Value)
            .ToDictionary(group => group.Key, group => group.Max(half => Width(half.Groups["width"].Value)), StringComparer.Ordinal);
        var members = PackedMembers(input.Groups["members"].Value, widths);

        // A program that reads the barycentrics itself has them as an entry parameter already.
        var barycentrics = "in_bary";

        if (!pixelHlsl.Contains(EntryBarycentrics, StringComparison.Ordinal))
        {
            barycentrics = "pin." + Barycentrics;
            members.Add($"  float3 {Barycentrics} : SV_Barycentrics;");
        }

        var group = input.Groups["members"];
        var hlsl = pixelHlsl[..group.Index] + string.Join("\n", members) + pixelHlsl[(group.Index + group.Length)..];

        foreach (var half in halves)
        {
            var register = half.Groups["register"].Value;
            var name = $"attr{half.Groups["half"].Value}{register}";
            var read = Interpolated(barycentrics, register, half.Groups["half"].Value == "hi", widths[register], Width(half.Groups["width"].Value));
            hlsl = Regex.Replace(hlsl, $@"\bpin\.{name}\b", read);
        }

        return hlsl;
    }

    /// <summary>The PSIn members with each half pair replaced by its packed input, declared where its first half was.</summary>
    private static List<string> PackedMembers(string members, Dictionary<string, int> widths)
    {
        var lines = new List<string>();
        var packed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in members.Split('\n'))
        {
            var half = HalfPattern().Match(line);

            if (!half.Success)
            {
                lines.Add(line);

                continue;
            }

            var register = half.Groups["register"].Value;

            if (packed.Add(register))
            {
                lines.Add($"  nointerpolation uint{Suffix(widths[register])} attrpk{register} : {PackedSemantic}{register};");
            }
        }

        return lines;
    }

    /// <summary>One half of each channel of a packed parameter at the pixel, from its three vertices.</summary>
    private static string Interpolated(string barycentrics, string register, bool high, int width, int used)
    {
        var shift = string.Empty;

        if (high)
        {
            shift = " >> 16";
        }

        var terms = Enumerable.Range(0, TriangleVertices).Select(vertex =>
            $"{barycentrics}.{Components[vertex]} * f16tof32(GetAttributeAtVertex(pin.attrpk{register}, {vertex}){shift})");
        var sum = $"({string.Join(" + ", terms)})";

        if (used < width)
        {
            return $"{sum}.{Components[..used]}";
        }

        return sum;
    }

    private static int Scalars(Match member)
    {
        var rows = 1;

        if (member.Groups["rows"].Success)
        {
            rows = int.Parse(member.Groups["rows"].Value, CultureInfo.InvariantCulture);
        }

        return rows * Width(member.Groups["width"].Value);
    }

    private static int Width(string digits)
    {
        if (digits.Length == 0)
        {
            return 1;
        }

        return int.Parse(digits, CultureInfo.InvariantCulture);
    }

    private static string Suffix(int width)
    {
        if (width == 1)
        {
            return string.Empty;
        }

        return width.ToString(CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"^struct PSIn \{\n(?<members>.*?)\n\};", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex PixelInputPattern();

    [GeneratedRegex(@"^[ \t]*(?:(?:nointerpolation|linear|noperspective|centroid|sample)[ \t]+)*(?:float|uint|int|bool|min16float|min16uint|min16int)(?<width>[234]?)[ \t]+\w+(?:\[(?<rows>\d+)\])?[ \t]*:[ \t]*(?<semantic>\w+)[ \t]*;[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex MemberPattern();

    [GeneratedRegex(@"^[ \t]*float(?<width>[234]?)[ \t]+attr(?<half>lo|hi)(?<register>\d+)[ \t]*:[ \t]*ATTR(?:LO|HI)\d+[ \t]*;[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex HalfPattern();
}
