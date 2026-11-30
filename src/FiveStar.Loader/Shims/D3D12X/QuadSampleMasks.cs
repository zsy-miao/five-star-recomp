// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// List slot 142: a 64-bit sample mask for a pixel quad, 16 bits a pixel (0x1400329e3). The game mostly sets all ones,
/// but also masks whole pixels of the quad (0xffff000000000000, 0x0000ffff00000000 and more): a stipple, which the
/// desktop has no state for. The masks come in complementary pairs with equal draw counts (w-c1: 0xffff00000000ffff
/// and 0x0000ffffffff0000 149 draws each, 0x0000ffff00000000 and 0xffff0000ffffffff 77 each, three more pairs), on the
/// G-buffer pipelines of static geometry: two levels of detail of one object dissolving into each other. Drawn
/// without the mask both cover every pixel and fight for the depth test.
/// <para>
/// The mask is kept per list and honoured by its coverage: a draw is made whole when its mask keeps more than half of
/// the quad's pixels, or half of them with the first pixel among them, and is left out otherwise, so of each pair
/// exactly one level is drawn (a dissolve becomes a switch at its half). Every draw recorded under another mask than
/// all ones is counted by pipeline and mask, drawn or left out.
/// </para>
/// </summary>
internal static unsafe class QuadSampleMasks
{
    /// <summary>Pipelines and masks listed in the summary, the most drawn first.</summary>
    private const int Listed = 12;

    private const int Pixels = 4;
    private const int PixelBits = 16;
    private const ulong PixelMask = 0xFFFF;

    private static readonly ConcurrentDictionary<(nint Pipeline, ulong Mask), long> Counts = new();
    private static long _masked;
    private static long _leftOut;

    /// <summary>Whether the mask is honoured by its coverage; off (<c>--draw-all-quad-masks</c>), every draw covers every pixel.</summary>
    public static bool Honoured { get; set; } = true;

    /// <summary>Draws left out because their mask kept the lesser half of the quad.</summary>
    public static long LeftOut => Interlocked.Read(ref _leftOut);

    /// <summary>Draws recorded under another mask than all ones so far.</summary>
    public static long MaskedDraws => Interlocked.Read(ref _masked);

    /// <summary>Distinct masks other than all ones that draws were recorded under.</summary>
    public static int Masks => Counts.Keys.Select(key => key.Mask).Distinct().Count();

    /// <summary>"; quad sample masks: ..." for the sample line; empty while every draw had the default mask.</summary>
    public static string Summary
    {
        get
        {
            if (MaskedDraws == 0)
            {
                return string.Empty;
            }

            // ToArray is the dictionary's own snapshot; ordering it directly copies it between two looks at its count,
            // which throws when a recording thread adds a pair in between.
            var top = Counts.ToArray().OrderByDescending(pair => pair.Value).Take(Listed)
                .Select(pair => string.Create(CultureInfo.InvariantCulture, $"{QueueProgress.PipelineName(pair.Key.Pipeline)} 0x{pair.Key.Mask:x16} x{pair.Value}"));

            return string.Create(CultureInfo.InvariantCulture, $"; quad sample masks: {MaskedDraws} draws under {Masks} masks other than all ones ({Counts.Count} pipeline and mask pairs), {LeftOut} of them left out as the lesser half of a cross-fade: {string.Join(", ", top)}");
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

    /// <summary>
    /// Whether a draw under <paramref name="mask"/> is made: it keeps more than half of the quad's pixels, or half of
    /// them with the first pixel among them. Of a mask and its complement exactly one is drawn.
    /// </summary>
    public static bool Draws(ulong mask)
    {
        int kept = 0;

        for (int pixel = 0; pixel < Pixels; pixel++)
        {
            if (((mask >> (pixel * PixelBits)) & PixelMask) != 0)
            {
                kept++;
            }
        }

        return kept > Pixels - kept || (kept == Pixels - kept && (mask & PixelMask) != 0);
    }

    /// <summary>A draw of <paramref name="list"/> is about to be recorded: counted when its mask is not all ones; true when it is to be left out.</summary>
    [HotPath]
    public static bool LeavesOut(XboxObject* list)
    {
        if (ListQuadMask.Of(list)->Cleared == 0)
        {
            return false;
        }

        bool drawn = !Honoured || Draws(Of(list));
        Count(RectangleListState.Of(list)->Pipeline, Of(list), drawn);

        return !drawn;
    }

    /// <summary>Forgets the counts (tests).</summary>
    public static void Reset()
    {
        Counts.Clear();
        Interlocked.Exchange(ref _masked, 0);
        Interlocked.Exchange(ref _leftOut, 0);
    }

    private static void Count(nint pipeline, ulong mask, bool drawn)
    {
        Interlocked.Increment(ref _masked);
        Counts.AddOrUpdate((pipeline, mask), 1, static (_, count) => count + 1);

        if (!drawn)
        {
            Interlocked.Increment(ref _leftOut);
        }
    }
}
