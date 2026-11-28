// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Formats.Memory;

namespace FiveStar.Cli.Memory;

/// <summary>
/// The census's DirectStorage rows: per window between two writes and in total, the requests and the game's backlog,
/// the workers' busy time (as worker-seconds per second), read waits, zlib and BCPack bytes and CPU time, and the
/// stored pages that repeated (what a decoded-page cache would have saved in this boot); then BCPack per codec.
/// </summary>
internal sealed class StorageReport
{
    private const double Mebibyte = 1 << 20;
    private const string Indent = "  ";

    private readonly CensusFile _census;

    public StorageReport(CensusFile census)
    {
        _census = census;
    }

    public void Write(TextWriter output)
    {
        var rows = _census.Storage;

        if (rows.Count == 0 || _census.TicksPerSecond == 0)
        {
            output.WriteLine("DirectStorage: no rows");

            return;
        }

        var table = new TextTable("until s", "requests", "backlog mean", "busy w-s/s", "read wait s", "zlib MiB in>out", "zlib s", "bcpack pages", "bcpack MiB in>out", "bcpack s", "repeats zlib/bcpack", "repeat MiB");
        var previous = new CensusStorageRow(0, new long[StorageMetrics.Count]);

        foreach (var row in rows)
        {
            Window(table, F(row.Seconds), previous, row);
            previous = row;
        }

        var last = rows[^1];
        Window(table, "total", new CensusStorageRow(0, new long[StorageMetrics.Count]), last);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"DirectStorage per window (the last row: the whole run); backlog at most {last[StorageMetric.BacklogMax]}, {last[StorageMetric.DistinctPages]} distinct stored pages"));
        table.Write(output, Indent);
        WriteCodecs(output, last);
    }

    private void Window(TextTable table, string label, CensusStorageRow from, CensusStorageRow to)
    {
        long Delta(int index) => to.Values[index] - from.Values[index];

        long Of(StorageMetric metric) => Delta((int)metric);

        double Seconds(long ticks) => ticks / (double)_census.TicksPerSecond;

        double span = Math.Max(to.Seconds - from.Seconds, double.Epsilon);
        long requests = Of(StorageMetric.Requests);
        long pages = 0, stored = 0, decoded = 0, ticks = 0;

        for (int codec = 1; codec <= StorageMetrics.Codecs; codec++)
        {
            pages += Delta(StorageMetrics.Codec(codec, StorageMetrics.Pages));
            stored += Delta(StorageMetrics.Codec(codec, StorageMetrics.InBytes));
            decoded += Delta(StorageMetrics.Codec(codec, StorageMetrics.OutBytes));
            ticks += Delta(StorageMetrics.Codec(codec, StorageMetrics.Ticks));
        }

        table.Row(
            label,
            requests,
            F(Of(StorageMetric.BacklogSum) / (double)Math.Max(requests, 1)),
            F(Seconds(Of(StorageMetric.BusyTicks)) / span),
            F(Seconds(Of(StorageMetric.ReadWaitTicks))),
            $"{F(Of(StorageMetric.ZlibInBytes) / Mebibyte)}>{F(Of(StorageMetric.ZlibOutBytes) / Mebibyte)}",
            F(Seconds(Of(StorageMetric.ZlibTicks))),
            pages,
            $"{F(stored / Mebibyte)}>{F(decoded / Mebibyte)}",
            F(Seconds(ticks)),
            $"{Of(StorageMetric.ZlibRepeats)}/{Of(StorageMetric.BcPackRepeats)}",
            F((Of(StorageMetric.ZlibRepeatBytes) + Of(StorageMetric.BcPackRepeatBytes)) / Mebibyte));
    }

    private void WriteCodecs(TextWriter output, CensusStorageRow total)
    {
        var table = new TextTable("codec", "pages", "stored MiB", "decoded MiB", "decode s", "MiB/s decoded");

        for (int codec = 1; codec <= StorageMetrics.Codecs; codec++)
        {
            long pages = total.Values[StorageMetrics.Codec(codec, StorageMetrics.Pages)];

            if (pages == 0)
            {
                continue;
            }

            double seconds = total.Values[StorageMetrics.Codec(codec, StorageMetrics.Ticks)] / (double)_census.TicksPerSecond;
            double decoded = total.Values[StorageMetrics.Codec(codec, StorageMetrics.OutBytes)] / Mebibyte;
            table.Row($"BC{codec}", pages, F(total.Values[StorageMetrics.Codec(codec, StorageMetrics.InBytes)] / Mebibyte), F(decoded), F(seconds), F(decoded / Math.Max(seconds, double.Epsilon)));
        }

        output.WriteLine("BCPack by codec, whole run");
        table.Write(output, Indent);
    }

    private static string F(double value)
    {
        return value.ToString("0.0", CultureInfo.InvariantCulture);
    }
}
