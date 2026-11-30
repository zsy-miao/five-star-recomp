// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FiveStar.Loader.Diagnostics;

/// <summary>
/// The stability report: one row per count that is 0 while an invariant of the port holds (no reader before its writer,
/// no stale copy, no page left protected, no call left unbound; docs/debugging.md lists them). Sources add a reader
/// each (<see cref="StabilitySources"/>). The report is a compact part of the sample line, a block at the end of a boot
/// and <c>stability.json</c> beside the captures, which <c>fivestar stability</c> turns into pass or fail: a hard row
/// above 0 fails.
/// </summary>
internal sealed class StabilityReport
{
    /// <summary>The file written into <c>--capture-dir</c>.</summary>
    public const string FileName = "stability.json";

    private const int FormatVersion = 1;
    private const string NotCounted = "-";

    /// <summary>What each invariant is about, by its number; index 0 is unused.</summary>
    private static readonly string[] Titles =
    [
        string.Empty, "waits", "stale copies", "indirect records", "pages", "unbound calls", "early completions", "addresses", "rings", "skipped work", "frames",
    ];

    private readonly List<StabilityRow> _rows = [];

    /// <summary>Adds a row; rows print in the order of their invariant, then as added.</summary>
    public void Add(int invariant, string name, bool hard, Func<long?> read, Func<string?>? detail = null)
    {
        if (invariant < 1 || invariant >= Titles.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(invariant));
        }

        lock (_rows)
        {
            _rows.Add(new StabilityRow(invariant, name, hard, read, detail, false));
        }
    }

    /// <summary>Adds a row that only informs (how much happened): shown in the block and the file, left out of the sample line's sums.</summary>
    public void AddInformation(int invariant, string name, Func<long?> read)
    {
        lock (_rows)
        {
            _rows.Add(new StabilityRow(invariant, name, false, read, null, true));
        }
    }

    /// <summary>Every row as it counts now.</summary>
    public IReadOnlyList<StabilityCount> Read()
    {
        StabilityRow[] rows;

        lock (_rows)
        {
            rows = [.. _rows.OrderBy(row => row.Invariant)];
        }

        return [.. rows.Select(row => new StabilityCount(row.Invariant, row.Name, row.Hard, row.Read(), row.Detail?.Invoke(), row.Information))];
    }

    /// <summary>
    /// "stability: I1 0 I4 2! ..." for the sample line: per invariant the sum of its rows, "-" when none is counted,
    /// "!" when a hard row is above 0.
    /// </summary>
    public string Compact()
    {
        var text = new StringBuilder("stability:");

        foreach (var invariant in Read().Where(count => !count.Information).GroupBy(count => count.Invariant))
        {
            var counted = invariant.Where(count => count.Count is not null).ToList();
            string sum = counted.Count == 0 ? NotCounted : counted.Sum(count => count.Count ?? 0).ToString(CultureInfo.InvariantCulture);
            string mark = invariant.Any(count => count.Fails) ? "!" : string.Empty;
            text.Append(CultureInfo.InvariantCulture, $" I{invariant.Key} {sum}{mark}");
        }

        return text.ToString();
    }

    /// <summary>The end-of-boot block: a line per invariant, then the verdict over the hard rows.</summary>
    public IReadOnlyList<string> Block()
    {
        var counts = Read();
        var lines = new List<string>();

        foreach (var invariant in counts.GroupBy(count => count.Invariant))
        {
            lines.Add($"[stability] I{invariant.Key} {Titles[invariant.Key]}: {string.Join(", ", invariant.Select(Describe))}");
        }

        var failed = counts.Where(count => count.Fails).ToList();
        int hard = counts.Count(count => count.Hard && count.Count is not null);
        int uncounted = counts.Count(count => count.Count is null);

        if (failed.Count == 0)
        {
            lines.Add($"[stability] => PASS: {hard} hard rows at 0, {uncounted} rows not counted");
        }
        else
        {
            lines.Add($"[stability] => FAIL: {string.Join("; ", failed.Select(count => string.Create(CultureInfo.InvariantCulture, $"I{count.Invariant} {count.Name} {count.Count}")))}");
        }

        return lines;
    }

    /// <summary>Whether a hard row is above 0 now.</summary>
    public bool Fails()
    {
        return Read().Any(count => count.Fails);
    }

    /// <summary>
    /// Writes the rows as JSON to <paramref name="path"/>: <c>ended</c> says whether the boot reached its end (a file
    /// left at false is a boot that died), <c>presents</c> how far it got.
    /// </summary>
    public void Write(string path, bool ended, long presents)
    {
        using var stream = new MemoryStream();

        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteNumber("version", FormatVersion);
            json.WriteBoolean("ended", ended);
            json.WriteNumber("presents", presents);
            json.WriteStartArray("rows");

            foreach (var count in Read())
            {
                WriteRow(json, count);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        File.WriteAllBytes(path, stream.ToArray());
    }

    private static void WriteRow(Utf8JsonWriter json, StabilityCount count)
    {
        json.WriteStartObject();
        json.WriteString("invariant", string.Create(CultureInfo.InvariantCulture, $"I{count.Invariant}"));
        json.WriteString("name", count.Name);
        json.WriteBoolean("hard", count.Hard);

        if (count.Information)
        {
            json.WriteBoolean("information", true);
        }

        if (count.Count is long value)
        {
            json.WriteNumber("count", value);
        }
        else
        {
            json.WriteNull("count");
        }

        if (count.Detail is not null)
        {
            json.WriteString("detail", count.Detail);
        }

        json.WriteEndObject();
    }

    /// <summary>"name N", "name N (detail)" or "name -".</summary>
    private static string Describe(StabilityCount count)
    {
        if (count.Count is not long value)
        {
            return $"{count.Name} {NotCounted}";
        }

        string detail = count.Detail is null || value == 0 ? string.Empty : $" ({count.Detail})";
        string information = count.Information ? " (information)" : string.Empty;

        return string.Create(CultureInfo.InvariantCulture, $"{count.Name} {value}{detail}{information}");
    }
}
