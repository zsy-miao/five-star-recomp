// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text.RegularExpressions;

namespace FiveStar.Cli.Stability;

/// <summary>The <c>present-N.png</c> files of a capture folder, as runs of consecutive presents.</summary>
internal static partial class CapturedFrames
{
    /// <summary>The runs of at least <paramref name="shortest"/> consecutive presents in <paramref name="folder"/>, earliest first.</summary>
    public static IReadOnlyList<IReadOnlyList<CapturedFrame>> Runs(string folder, int shortest)
    {
        var frames = new List<CapturedFrame>();

        foreach (string path in Directory.EnumerateFiles(folder, "present-*.png"))
        {
            var match = PresentName().Match(Path.GetFileName(path));

            if (match.Success)
            {
                frames.Add(new CapturedFrame(long.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture), path));
            }
        }

        var runs = new List<IReadOnlyList<CapturedFrame>>();
        var run = new List<CapturedFrame>();

        foreach (var frame in frames.OrderBy(frame => frame.Present))
        {
            if (run.Count != 0 && frame.Present != run[^1].Present + 1)
            {
                runs.Add(run);
                run = [];
            }

            run.Add(frame);
        }

        runs.Add(run);

        return [.. runs.Where(found => found.Count >= shortest)];
    }

    [GeneratedRegex(@"^present-(\d+)\.png$", RegexOptions.CultureInvariant)]
    private static partial Regex PresentName();
}
