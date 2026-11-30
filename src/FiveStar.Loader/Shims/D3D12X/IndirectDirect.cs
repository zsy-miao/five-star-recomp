// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using FiveStar.Loader.Shims.D3D12X.Binding;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// An ExecuteIndirect run on the game's own record buffer, with no clamped copy of ours in between. The console
/// validates nothing: every record it executes is valid, so the clamp (<see cref="IndirectClamp"/>) only protects
/// against producers the loader skipped, and a copy is one more thing that can be read at another time than the draw.
/// Taken here: a mesh draw without a count buffer whose pipeline is named in <see cref="Texts"/> (the G-buffer and
/// cascade shadow pipelines: about 770,000 of a boot's 1.3 million mesh ExecuteIndirects; with every mesh pipeline
/// taken, w-c9 drew a stretched band across the picture in 2 of 40 frames, so the others stay clamped until the
/// family is found: the clamp also forces a mesh record's second and third counts to at most 1, which the desktop
/// multiplies in and the console does not read), while no draw or dispatch was skipped for a pipeline still being built during the last
/// <see cref="QuietPresents"/> presents and no dispatch of its own recording was. Passes held by
/// <c>--skip-pipelines</c> are skipped in every frame and do not count: the picture is judged with them held.
/// Everything else is clamped as before.
/// </summary>
internal static unsafe class IndirectDirect
{
    /// <summary>Presents after a skip for a pending pipeline during which records are clamped again.</summary>
    public const long QuietPresents = 2;

    /// <summary>Long before any present, and far enough from the smallest value to subtract from.</summary>
    private const long Never = long.MinValue >> 1;

    private static readonly ConcurrentDictionary<nint, bool> Named = new();
    private static readonly ConcurrentDictionary<nint, bool> Held = new();
    private static IReadOnlyList<string> _texts = ["PS_Deferred", "PS_TexturedDeferred", "CascadeShadows"];
    private static long _lastSkip = Never;
    private static long _direct;
    private static long _behindSkip;
    private static long _ordered;

    /// <summary>The pipeline name texts whose mesh draws run on the game's records (<c>--direct-indirect</c>; empty: none).</summary>
    public static IReadOnlyList<string> Texts
    {
        get => _texts;
        set
        {
            _texts = value;
            Named.Clear();
        }
    }

    /// <summary>ExecuteIndirects run on the game's own records so far.</summary>
    public static long Ran => Interlocked.Read(ref _direct);

    /// <summary>ExecuteIndirects of the named pipelines clamped because work was skipped shortly before.</summary>
    public static long ClampedBehindSkip => Interlocked.Read(ref _behindSkip);

    /// <summary>"; direct indirect: ..." for the sample line (empty when off), then the mesh record census when that is on.</summary>
    public static string Summary
    {
        get
        {
            if (_texts.Count == 0)
            {
                return MeshRecordCensus.Summary;
            }

            return string.Create(CultureInfo.InvariantCulture, $"; direct indirect ({string.Join(",", _texts)}): {Ran} mesh ExecuteIndirects ran on the game's own records ({Interlocked.Read(ref _ordered)} argument fetches ordered after earlier writes), {ClampedBehindSkip} clamped behind skipped work{MeshRecordCensus.Summary}");
        }
    }

    /// <summary>A draw or dispatch was skipped because <paramref name="standIn"/> (named <paramref name="name"/>) is not built.</summary>
    public static void Skipped(nint standIn, string name)
    {
        if (!Held.GetOrAdd(standIn, static (_, text) => Pipelines.SkippedPipelines.Skips(text), name))
        {
            Volatile.Write(ref _lastSkip, SubmissionEpochs.Present);
        }
    }

    /// <summary>Whether the ExecuteIndirect of <paramref name="call"/> on <paramref name="list"/> runs on the game's records.</summary>
    [HotPath]
    public static bool Takes(XboxObject* list, IndirectCall call, nint arguments, nint count)
    {
        nint pipeline = RectangleListState.Of(list)->Pipeline;

        if (_texts.Count == 0 || !ClampBarriers.Enhanced || call.Kind != IndirectClamp.MeshKind || count != 0 || arguments == 0 || !IsNamed(pipeline))
        {
            return false;
        }

        if (SubmissionEpochs.Present - Volatile.Read(ref _lastSkip) <= QuietPresents || CommandListBindings.Of(list)->ProducerSkipped != 0)
        {
            Interlocked.Increment(ref _behindSkip);

            return false;
        }

        Interlocked.Increment(ref _direct);

        return true;
    }

    /// <summary>
    /// Before the ExecuteIndirect: the argument fetch waits for the writes the list recorded since the last such wait or
    /// in an earlier segment (<see cref="ClampBarriers.BeforeDirect"/>). Without it the fetch could read records the
    /// game's culling had not finished writing: stretched bands and smears across the picture for one frame, about 9%
    /// of the frames at the Move around prompt with the graphics heap in video memory, none with the wait.
    /// </summary>
    [HotPath]
    public static void Order(XboxObject* list)
    {
        var scratch = ListIndirectScratch.Of(list);
        int segment = ListSegments.Of(list)->Count + 1;

        if (scratch->DirectOrdered == segment)
        {
            return;
        }

        ClampBarriers.BeforeDirect(list->Inner);
        scratch->DirectOrdered = segment;
        Interlocked.Increment(ref _ordered);
    }

    /// <summary>Forgets skips and counts (tests).</summary>
    public static void Reset()
    {
        Volatile.Write(ref _lastSkip, Never);
        Interlocked.Exchange(ref _direct, 0);
        Interlocked.Exchange(ref _behindSkip, 0);
        Named.Clear();
        Held.Clear();
    }

    private static bool IsNamed(nint pipeline)
    {
        return pipeline != 0 && Named.GetOrAdd(pipeline, static key =>
        {
            string name = QueueProgress.PipelineName(key);

            return _texts.Any(text => name.Contains(text, StringComparison.Ordinal));
        });
    }
}
