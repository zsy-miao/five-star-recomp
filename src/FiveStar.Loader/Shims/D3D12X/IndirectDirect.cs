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
/// family is found: the clamp runs a mesh record as (x, 1, 1), as the console reads it, while the desktop multiplies in
/// the second and third counts of a direct one, see <see cref="Check"/>), while no draw or dispatch was skipped for a pipeline still being built during the last
/// <see cref="QuietPresents"/> presents and no dispatch of its own recording was. Passes held by
/// <c>--skip-pipelines</c> are skipped in every frame and do not count: the picture is judged with them held.
/// Everything else is clamped as before.
/// </summary>
internal static unsafe class IndirectDirect
{
    /// <summary>Presents after a skip for a pending pipeline during which records are clamped again.</summary>
    public const long QuietPresents = 2;

    /// <summary>One direct ExecuteIndirect in this many has its first record's counts checked (<see cref="Check"/>); a power of two.</summary>
    public const long CheckedEvery = 64;

    private const int RecordCounts = 3;

    /// <summary>Long before any present, and far enough from the smallest value to subtract from.</summary>
    private const long Never = long.MinValue >> 1;

    private static readonly ConcurrentDictionary<nint, bool> Named = new();
    private static readonly ConcurrentDictionary<nint, bool> Held = new();
    private static IReadOnlyList<string> _texts = ["PS_Deferred", "PS_TexturedDeferred", "CascadeShadows"];
    private static long _lastSkip = Never;
    private static long _direct;
    private static long _behindSkip;
    private static long _ordered;
    private static long _checked;
    private static long _odd;
    private static (uint X, uint Y, uint Z) _lastOdd;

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

            return string.Create(CultureInfo.InvariantCulture, $"; direct indirect ({string.Join(",", _texts)}): {Ran} mesh ExecuteIndirects ran on the game's own records ({Interlocked.Read(ref _ordered)} argument fetches ordered after earlier writes), {ClampedBehindSkip} clamped behind skipped work; {Interlocked.Read(ref _odd)} of {Interlocked.Read(ref _checked)} checked first records had a second or third count other than 1 (last ({_lastOdd.X}, {_lastOdd.Y}, {_lastOdd.Z})){MeshRecordCensus.Summary}");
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

    /// <summary>
    /// A direct ExecuteIndirect hands the game's three counts to the desktop, which multiplies them, where the console
    /// reads the first only (the clamp runs a record as (x, 1, 1)). A sampled call's first record is read where the CPU
    /// sees it, at <paramref name="at"/> (what an earlier frame's pass left there), and counted when its first count is
    /// above 0 and its second or third is not 1: a pipeline whose records hold that must not run direct.
    /// </summary>
    public static void Check(nint at)
    {
        uint* counts = stackalloc uint[RecordCounts];

        if (at == 0 || !MeshRecordCensus.TryRead(at, counts, RecordCounts * sizeof(uint)))
        {
            return;
        }

        Interlocked.Increment(ref _checked);

        if (counts[0] != 0 && (counts[1] != 1 || counts[RecordCounts - 1] != 1))
        {
            _lastOdd = (counts[0], counts[1], counts[RecordCounts - 1]);
            Interlocked.Increment(ref _odd);
        }
    }

    /// <summary>Forgets skips and counts (tests).</summary>
    public static void Reset()
    {
        Volatile.Write(ref _lastSkip, Never);
        Interlocked.Exchange(ref _direct, 0);
        Interlocked.Exchange(ref _behindSkip, 0);
        Interlocked.Exchange(ref _checked, 0);
        Interlocked.Exchange(ref _odd, 0);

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
