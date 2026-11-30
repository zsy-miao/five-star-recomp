// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using FiveStar.Loader.Diagnostics;

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// <c>--table-census</c>: how the game writes the records of its shader-visible view heap, for a mirror that would take
/// records where the game writes them (its table filler, 0x144d9efd0) instead of reading them back from title memory.
/// The console's GPU reads a table's records from the heap when the work runs, so the mirror at submission shows a draw
/// what the console would, unless the game rewrites a record while a submission that reads it may still run. Counted:
/// records the window mirror found changed twice with no submission begun in between; records changed between a bind
/// and their submission (expected: the console reads them at execution too); records changed while a submission that
/// mirrored them had not finished on the GPU, by that submission's pipeline (a lower bound: a change is seen only at the
/// next compare); and views the shim wrote anew, with the game code that asked for the first ones at slots 12 to 16.
/// </summary>
internal static class TableRewrites
{
    /// <summary><see cref="Written"/>'s epoch for a view the shim created at the slot (not a mirror).</summary>
    public const ulong Created = ulong.MaxValue;

    private const int Shown = 8;
    private const uint BindMark = 1u << 31;
    private const uint EpochMask = BindMark - 1;
    private const uint FirstWatched = 12;
    private const uint LastWatched = 16;
    private const int CallersLogged = 40;
    private const int Frames = 4;

    private static readonly ConcurrentDictionary<nint, long> AfterSubmission = new();

    private static uint[] _last = [];
    private static int[] _rewrites = [];
    private static int[] _created = [];
    private static uint[] _readEpoch = [];
    private static nint[] _readPipeline = [];
    private static long _twiceBeforeSubmission;
    private static long _changedSinceBind;
    private static long _changedInFlight;
    private static int _callersLogged;

    /// <summary>Set by the host (<c>--table-census</c>).</summary>
    public static bool Enabled { get; set; }

    /// <summary>"; table census: ..." for the sample line; empty when off.</summary>
    public static string Summary
    {
        get
        {
            if (!Enabled)
            {
                return string.Empty;
            }

            var text = new StringBuilder();

            text.Append(CultureInfo.InvariantCulture, $"; table census: {Interlocked.Read(ref _twiceBeforeSubmission)} records changed twice between two submissions, {Interlocked.Read(ref _changedSinceBind)} changed between their bind and their submission ({Top(_rewrites)}); ");
            text.Append(CultureInfo.InvariantCulture, $"{Interlocked.Read(ref _changedInFlight)} changed while a submission that mirrored them may still run (by its pipeline: ");
            text.Append(string.Join(", ", AfterSubmission.ToArray().OrderByDescending(pair => pair.Value).Take(Shown).Select(pair => string.Create(CultureInfo.InvariantCulture, $"{QueueProgress.PipelineName(pair.Key)} x{pair.Value}"))));
            text.Append(CultureInfo.InvariantCulture, $"); views written anew by the shim: {Top(_created)}");

            return text.ToString();
        }
    }

    /// <summary>The shader-visible view heap's record count.</summary>
    public static void Attach(uint count)
    {
        if (!Enabled)
        {
            return;
        }

        _last = new uint[count];
        _rewrites = new int[count];
        _created = new int[count];
        _readEpoch = new uint[count];
        _readPipeline = new nint[count];
    }

    /// <summary>Submission <paramref name="epoch"/> mirrored record <paramref name="index"/> for work of <paramref name="pipeline"/>.</summary>
    [HotPath]
    public static void Read(uint index, ulong epoch, nint pipeline)
    {
        if (index < _readEpoch.Length)
        {
            _readEpoch[index] = (uint)epoch;
            _readPipeline[index] = pipeline;
        }
    }

    /// <summary>
    /// Record <paramref name="index"/> of the view heap was written anew: mirrored at a bind or a draw's reach (0), for
    /// the submission <paramref name="epoch"/>, or created by the shim (<see cref="Created"/>).
    /// </summary>
    [HotPath]
    public static void Written(uint index, ulong epoch)
    {
        var last = _last;

        if (index >= last.Length)
        {
            return;
        }

        InFlight(index);

        if (epoch == Created)
        {
            Interlocked.Increment(ref _created[index]);
            Caller(index);

            return;
        }

        uint begun = (uint)SubmissionEpochs.Begun & EpochMask;
        uint mark = (uint)epoch & EpochMask;

        if (epoch == 0)
        {
            mark = begun | BindMark;
        }

        uint previous = Interlocked.Exchange(ref last[index], mark);
        bool byBind = (previous & BindMark) != 0;

        if (epoch == 0 && byBind && (previous & EpochMask) == begun)
        {
            Interlocked.Increment(ref _twiceBeforeSubmission);
            Interlocked.Increment(ref _rewrites[index]);
        }
        else if (epoch != 0 && byBind)
        {
            Interlocked.Increment(ref _changedSinceBind);
            Interlocked.Increment(ref _rewrites[index]);
        }
    }

    /// <summary>The record changed while the submission that mirrored it last had not finished: the GPU may still read it.</summary>
    private static void InFlight(uint index)
    {
        uint read = _readEpoch[index];

        if (read == 0 || read <= (uint)SubmissionEpochs.PassedNow())
        {
            return;
        }

        Interlocked.Increment(ref _changedInFlight);
        AfterSubmission.AddOrUpdate(_readPipeline[index], 1, static (_, count) => count + 1);
    }

    /// <summary>The game code that asked for one of the first views at slots 12 to 16, logged.</summary>
    private static void Caller(uint index)
    {
        if (index < FirstWatched || index > LastWatched || Interlocked.Increment(ref _callersLogged) > CallersLogged)
        {
            return;
        }

        var runtime = ShimContext.Runtime;
        var frames = ReturnAddresses.Scan(runtime.Images, Frames);
        string named = string.Join(" <- ", frames.Select(address => runtime.Images.Describe(address)));
        runtime.Log.Info($"  [table census] view slot #{index} written anew, from {named}");
    }

    /// <summary>The most counted slots of <paramref name="counts"/>, "#slot xN".</summary>
    private static string Top(int[] counts)
    {
        return string.Join(", ", Enumerable.Range(0, counts.Length).Where(i => counts[i] != 0).OrderByDescending(i => counts[i]).Take(Shown).Select(i => string.Create(CultureInfo.InvariantCulture, $"#{i} x{counts[i]}")));
    }
}
