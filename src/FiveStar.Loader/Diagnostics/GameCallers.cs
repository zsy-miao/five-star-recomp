// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Loading;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Diagnostics;

/// <summary>
/// The game frames on the calling thread's stack, for a shim that wants to name who called it (the code that stamps the
/// decoration atlas, the code that reads the decoration packs): the return addresses inside mapped images, innermost first.
/// </summary>
internal static unsafe class GameCallers
{
    private const int Frames = 48;
    private const int Shown = 10;

    /// <summary>"game+0x... (fn ...) &lt;- ..." for the calling thread; "no game frame" when none is mapped code.</summary>
    public static string Describe(ImageTable images)
    {
        nint* frames = stackalloc nint[Frames];
        int count = Kernel32.RtlCaptureStackBackTrace(0, Frames, frames, null);
        var shown = new List<string>(Shown);

        for (int i = 0; i < count && shown.Count < Shown; i++)
        {
            if (images.FindByAddress(frames[i]) is not null)
            {
                shown.Add(images.Describe(frames[i]));
            }
        }

        if (shown.Count == 0)
        {
            return "no game frame";
        }

        return string.Join(" <- ", shown);
    }
}
