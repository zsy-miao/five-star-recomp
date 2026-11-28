// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Cli.Memory;

/// <summary>Rows of cells printed in columns as wide as their widest cell: text left-aligned, numbers right-aligned.</summary>
internal sealed class TextTable
{
    private readonly List<string[]> _rows = [];

    public TextTable(params string[] header)
    {
        _rows.Add(header);
    }

    public void Row(params object[] cells)
    {
        _rows.Add([.. cells.Select(cell => Convert.ToString(cell, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)]);
    }

    public void Write(TextWriter output, string indent)
    {
        int columns = _rows.Max(row => row.Length);
        var widths = Enumerable.Range(0, columns).Select(c => _rows.Where(row => c < row.Length).Max(row => row[c].Length)).ToArray();

        foreach (var row in _rows)
        {
            var cells = row.Select((cell, c) => Pad(cell, widths[c]));
            output.WriteLine(indent + string.Join("  ", cells).TrimEnd());
        }
    }

    private static string Pad(string cell, int width)
    {
        if (cell.Length > 0 && (char.IsDigit(cell[0]) || cell[0] == '-'))
        {
            return cell.PadLeft(width);
        }

        return cell.PadRight(width);
    }
}
