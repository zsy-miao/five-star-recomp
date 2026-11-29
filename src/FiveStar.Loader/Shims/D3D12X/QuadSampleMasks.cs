// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// List slot 142: a 64-bit sample mask for a pixel quad, 16 bits a pixel (0x1400329e3). The game mostly sets all ones,
/// but also masks whole pixels of the quad (0xffff000000000000, 0x0000ffff00000000 and more): a stipple, which the
/// desktop has no state for. The mask is kept per list and every draw recorded under another mask than all ones is
/// counted by pipeline and mask, for the sample line and the stability report.
/// </summary>
internal static unsafe class QuadSampleMasks
{
    /// <summary>Pipelines and masks listed in the summary, the most drawn first.</summary>
    private const int Listed = 12;

    private static readonly ConcurrentDictionary<(nint Pipeline, ulong Mask), long> Draws = new();
    private static long _masked;

    /// <summary>Draws recorded under another mask than all ones so far.</summary>
    public static long MaskedDraws => Interlocked.Read(ref _masked);

    /// <summary>Distinct masks other than all ones that draws were recorded under.</summary>
    public static int Masks => Draws.Keys.Select(key => key.Mask).Distinct().Count();

    /// <summary>"; quad sample masks: ..." for the sample line; empty while every draw had the default mask.</summary>
    public static string Summary
    {
        get
        {
            if (MaskedDraws == 0)
            {
                return string.Empty;
            }

            var top = Draws.OrderByDescending(pair => pair.Value).Take(Listed)
                .Select(pair => string.Create(CultureInfo.InvariantCulture, $"{QueueProgress.PipelineName(pair.Key.Pipeline)} 0x{pair.Key.Mask:x16} x{pair.Value}"));

            return string.Create(CultureInfo.InvariantCulture, $"; quad sample masks: {MaskedDraws} draws under {Masks} masks other than all ones ({Draws.Count} pipeline and mask pairs): {string.Join(", ", top)}");
        }
    }

    /// <summary><paramref name="list"/> sets <paramref name="mask"/> for the draws that follow.</summary>
    [HotPath]
    public static void Set(XboxObject* list, ulong mask)
    {
        ListQuadMask.Of(list)->Cleared = ~mask;
    }

    /// <summary>The mask the next draw of <paramref name="list"/> is recorded under.</summary>
    [HotPath]
    public static ulong Of(XboxObject* list)
    {
        return ~ListQuadMask.Of(list)->Cleared;
    }

    /// <summary>A draw of <paramref name="list"/> with <paramref name="pipeline"/> is recorded: counted when its mask is not all ones.</summary>
    [HotPath]
    public static void Drew(XboxObject* list, nint pipeline)
    {
        if (ListQuadMask.Of(list)->Cleared != 0)
        {
            Count(pipeline, Of(list));
        }
    }

    /// <summary>Forgets the counts (tests).</summary>
    public static void Reset()
    {
        Draws.Clear();
        Interlocked.Exchange(ref _masked, 0);
    }

    private static void Count(nint pipeline, ulong mask)
    {
        Interlocked.Increment(ref _masked);
        Draws.AddOrUpdate((pipeline, mask), 1, static (_, count) => count + 1);
    }
}
