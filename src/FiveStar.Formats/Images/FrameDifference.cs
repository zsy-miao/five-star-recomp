// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Images;

/// <summary>How much two frames of one size differ, in square blocks of pixels.</summary>
public static class FrameDifference
{
    private const int BytesPerPixel = 4;
    private const int ColourChannels = 3;

    /// <summary>
    /// The mean absolute difference per colour channel (0 to 255) of each <paramref name="block"/> by
    /// <paramref name="block"/> square, rows first, <c>width / block</c> squares a row; the pixels past the last whole
    /// square are left out.
    /// </summary>
    public static double[] Blocks(RgbaImage first, RgbaImage second, int block)
    {
        if (first.Width != second.Width || first.Height != second.Height)
        {
            throw new ArgumentException($"frames of {first.Width}x{first.Height} and {second.Width}x{second.Height} cannot be compared");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(block, 1);
        int columns = first.Width / block;
        int rows = first.Height / block;
        double[] differences = new double[columns * rows];

        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                differences[(row * columns) + column] = Sum(first, second, column * block, row * block, block) / (double)(block * block * ColourChannels);
            }
        }

        return differences;
    }

    /// <summary>The summed absolute colour differences of the square at (<paramref name="left"/>, <paramref name="top"/>).</summary>
    private static long Sum(RgbaImage first, RgbaImage second, int left, int top, int block)
    {
        long sum = 0;

        for (int y = top; y < top + block; y++)
        {
            int at = ((y * first.Width) + left) * BytesPerPixel;
            var a = first.Pixels.AsSpan(at, block * BytesPerPixel);
            var b = second.Pixels.AsSpan(at, block * BytesPerPixel);

            for (int i = 0; i < a.Length; i++)
            {
                // Alpha, the last byte of each pixel, is left out.
                if (i % BytesPerPixel < ColourChannels)
                {
                    sum += Math.Abs(a[i] - b[i]);
                }
            }
        }

        return sum;
    }
}
