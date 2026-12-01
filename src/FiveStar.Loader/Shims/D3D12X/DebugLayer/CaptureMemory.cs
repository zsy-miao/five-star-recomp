// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Graphics.Replay;
using FiveStar.Loader.Shims.D3D12X.Binding;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// The game memory a capture reaches through the address map (<see cref="CapturePlan.Memory"/>): the ranges in whole
/// 64 KiB pages, merged where they meet, each copied from the desktop buffers the map names for its pages
/// (<see cref="GameMemoryViews.Locate"/>), as the program reads them; a page with no view stays zeros.
/// </summary>
internal static class CaptureMemory
{
    /// <summary>The address map's page (rdna_prelude gpu_page, <see cref="FiveStar.Shaders.Translation.AddressMap"/>).</summary>
    public const ulong PageBytes = 1 << 16;

    private const ulong PageMask = PageBytes - 1;
    private const ulong BeforeAndAfter = 2;
    private const int KeptParts = 2;
    private const string HexPrefix = "0x";

    /// <summary>Descriptors of a range's view pair: a raw SRV, then its raw UAV.</summary>
    public const uint PairSize = 2;

    /// <summary>
    /// Console address ranges every capture keeps, whatever the cap and whether or not the planner found them
    /// (<c>--capture-dispatch-keep</c>): a pool range of instance records or a constant buffer the program reaches
    /// through a pointer it builds itself, which a replay would otherwise read as zeros.
    /// </summary>
    public static IReadOnlyList<(ulong Start, ulong Bytes)> Kept { get; set; } = [];

    /// <summary><c>&lt;hex address&gt;+&lt;hex bytes&gt;,...</c> (0x optional); null when an entry does not parse.</summary>
    public static IReadOnlyList<(ulong Start, ulong Bytes)>? ParseKept(string text)
    {
        var ranges = new List<(ulong Start, ulong Bytes)>();

        foreach (var entry in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('+');

            if (parts.Length != KeptParts || !Hex(parts[0], out ulong start) || !Hex(parts[1], out ulong bytes) || bytes == 0)
            {
                return null;
            }

            ranges.Add((start, bytes));
        }

        return ranges;
    }

    /// <summary>Makes a source of each merged range and gives it a view pair in the replay heap, from <paramref name="firstPair"/>.</summary>
    public static void Map(CapturePlan plan, GameMemoryViews views, uint firstPair)
    {
        uint pair = firstPair;

        // The kept ranges come first and pass the cap; then the ranges the tables name: the cap then cuts what was only
        // found through a buffer.
        var named = Merged(plan.Memory);
        var all = Merged(plan.Memory.Concat(plan.Pointed).Concat(Kept));
        var kept = Merged(Kept);

        foreach (var (start, end) in all.OrderBy(range => !Overlaps(kept, range)).ThenBy(range => !Overlaps(named, range)).ThenBy(range => range.Start))
        {
            ulong bytes = end - start;
            bool keep = Overlaps(kept, (start, end));

            if (!keep && plan.SourceBytes + (BeforeAndAfter * bytes) > CaptureViews.MaxSourceBytes)
            {
                plan.Notes.Add($"game memory 0x{start:x} + 0x{bytes:x} not kept: past the capture's cap");

                continue;
            }

            var pieces = Pieces(views, start, end, out ulong missing);

            // No page of it in the map: the program reads the null views there, as a replay does without the range.
            if (pieces.Count == 0)
            {
                continue;
            }

            if (missing != 0)
            {
                plan.Notes.Add($"game memory 0x{start:x} + 0x{bytes:x}: {missing} pages without a view in the address map, kept as zeros");
            }

            if (keep)
            {
                plan.Notes.Add($"game memory 0x{start:x} + 0x{bytes:x} kept whatever the cap (--capture-dispatch-keep)");
            }

            var shape = new CapturedResource($"memory-{plan.Mapped.Count}", $"game memory 0x{start:x} + 0x{bytes:x}", CapturedResource.BufferDimension, bytes, 1, 1, 1, 0, 0, bytes, null, null)
            {
                ConsoleAddress = start,
            };
            var source = new CaptureSource(shape, pieces, 0, 0) { Output = true };
            plan.Sources.Add(source);
            plan.SourceBytes += BeforeAndAfter * bytes;
            plan.Mapped.Add((source, pair));
            pair += PairSize;
        }
    }

    private static bool Overlaps(List<(ulong Start, ulong End)> ranges, (ulong Start, ulong End) range)
    {
        return ranges.Exists(known => known.Start < range.End && range.Start < known.End);
    }

    private static bool Hex(string text, out ulong value)
    {
        var digits = text.StartsWith(HexPrefix, StringComparison.OrdinalIgnoreCase) ? text[HexPrefix.Length..] : text;

        return ulong.TryParse(digits, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    /// <summary>The ranges in whole pages, sorted, those that overlap or touch joined.</summary>
    private static List<(ulong Start, ulong End)> Merged(IEnumerable<(ulong Start, ulong Bytes)> ranges)
    {
        var merged = new List<(ulong Start, ulong End)>();

        foreach (var (start, end) in ranges.Select(range => (range.Start & ~PageMask, (range.Start + range.Bytes + PageMask) & ~PageMask)).OrderBy(range => range.Item1))
        {
            if (merged.Count > 0 && start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));

                continue;
            }

            merged.Add((start, end));
        }

        return merged;
    }

    /// <summary>The copies of [<paramref name="start"/>, <paramref name="end"/>), pages next to each other in one buffer joined.</summary>
    private static List<CapturePiece> Pieces(GameMemoryViews views, ulong start, ulong end, out ulong missing)
    {
        var pieces = new List<CapturePiece>();
        missing = 0;

        for (ulong page = start; page < end; page += PageBytes)
        {
            if (!views.Locate(page, out nint buffer, out ulong offset))
            {
                missing++;

                continue;
            }

            if (pieces.Count > 0)
            {
                var last = pieces[^1];

                if (last.Buffer == buffer && last.SourceOffset + last.Bytes == offset && last.TargetOffset + last.Bytes == page - start)
                {
                    pieces[^1] = last with { Bytes = last.Bytes + PageBytes };

                    continue;
                }
            }

            pieces.Add(new CapturePiece(buffer, offset, page - start, PageBytes));
        }

        return pieces;
    }
}
