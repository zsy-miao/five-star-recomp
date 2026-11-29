// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;

namespace FiveStar.Cli.Stability;

/// <summary>
/// A boot's stability.json, as the loader writes it into <c>--capture-dir</c>: whether the boot reached its end, how
/// many presents it made, and its rows.
/// </summary>
internal sealed record StabilityRows(bool Ended, long Presents, IReadOnlyList<StabilityRowCount> Rows)
{
    /// <summary>The loader's file name.</summary>
    public const string FileName = "stability.json";

    /// <summary>Reads <paramref name="path"/>.</summary>
    public static StabilityRows Read(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = json.RootElement;
        var rows = new List<StabilityRowCount>();

        foreach (var row in root.GetProperty("rows").EnumerateArray())
        {
            long? count = null;
            string? detail = null;

            if (row.GetProperty("count").ValueKind == JsonValueKind.Number)
            {
                count = row.GetProperty("count").GetInt64();
            }

            if (row.TryGetProperty("detail", out var text))
            {
                detail = text.GetString();
            }

            rows.Add(new StabilityRowCount(row.GetProperty("invariant").GetString() ?? string.Empty, row.GetProperty("name").GetString() ?? string.Empty, row.GetProperty("hard").GetBoolean(), count, detail));
        }

        return new StabilityRows(root.GetProperty("ended").GetBoolean(), root.GetProperty("presents").GetInt64(), rows);
    }
}
