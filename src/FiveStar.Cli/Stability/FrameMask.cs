// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace FiveStar.Cli.Stability;

/// <summary>
/// The regions of the frame that move while the scene is still (a pulsing button hint, a clock): a text file with one
/// rectangle a line, <c>x y width height</c> in pixels of the capture; <c>#</c> starts a comment. A block that touches
/// a rectangle is left out of the frame metric.
/// </summary>
internal sealed class FrameMask
{
    private const int Fields = 4;
    private const int WidthField = 2;
    private const int HeightField = 3;

    private readonly List<(int X, int Y, int Width, int Height)> _regions = [];

    /// <summary>A mask of the rectangles in <paramref name="lines"/>.</summary>
    public FrameMask(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            string text = line.Split('#')[0].Trim();

            if (text.Length == 0)
            {
                continue;
            }

            int[] fields = [.. text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(field => int.Parse(field, CultureInfo.InvariantCulture))];

            if (fields.Length != Fields)
            {
                throw new FormatException($"mask line \"{line}\": x y width height");
            }

            _regions.Add((fields[0], fields[1], fields[WidthField], fields[HeightField]));
        }
    }

    /// <summary>A mask that leaves nothing out.</summary>
    public static FrameMask None { get; } = new([]);

    /// <summary>The rectangles.</summary>
    public int Count => _regions.Count;

    /// <summary>Whether the square of <paramref name="block"/> pixels at (<paramref name="x"/>, <paramref name="y"/>) touches a rectangle.</summary>
    public bool Covers(int x, int y, int block)
    {
        foreach (var region in _regions)
        {
            if (x < region.X + region.Width && x + block > region.X && y < region.Y + region.Height && y + block > region.Y)
            {
                return true;
            }
        }

        return false;
    }
}
