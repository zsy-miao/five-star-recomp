// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Where texture fills spend their time, by the kind of thread that runs them (a game thread making a texture, the
/// refresh worker's, the submission's frame check) and by stage (reading and hashing memory, taking an upload slot,
/// waiting for the slot's previous GPU copy, making its upload buffer, detiling, recording, submitting), with the game
/// submissions that had to wait on the GPU for uploads. The sample line sums it; <c>--texture-upload-profile
/// &lt;csv&gt;</c> writes one row a frame, to set the frames' own time against them.
/// </summary>
internal static class TextureUploadProfile
{
    /// <summary>A game thread: a texture made (slot 133) or a view's texture made (slot 70), filled before the call returns.</summary>
    public const int Game = 0;

    /// <summary>The refresh worker's threads.</summary>
    public const int Worker = 1;

    /// <summary>A submission's frame check (CPU-mapped textures), or its wait with <c>--texture-refresh-wait</c>.</summary>
    public const int Submission = 2;

    public const int Read = 0;
    public const int Layout = 1;
    public const int Slot = 2;
    public const int PreviousCopy = 3;
    public const int Staging = 4;
    public const int Detile = 5;
    public const int Record = 6;
    public const int Submit = 7;

    private const int Kinds = 3;
    private const int Stages = 8;
    private const double MillisecondsPerSecond = 1000.0;
    private const int MebibyteShift = 20;

    private static readonly string[] KindNames = ["game", "worker", "submission"];
    private static readonly string[] StageNames = ["read", "layout", "slot", "previous copy", "upload buffer", "detile", "record", "submit"];

    /// <summary>Ms of a game thread's fills in one frame, bucket bounds (frames past the last count in one more).</summary>
    private static readonly double[] Bounds = [1, 4, 16, 64, 256];

    private static readonly long[] FrameTicks = new long[Kinds * Stages];
    private static readonly long[] TotalTicks = new long[Kinds * Stages];
    private static readonly long[] FrameBytes = new long[Kinds];
    private static readonly long[] TotalBytes = new long[Kinds];
    private static readonly long[] GameFrames = new long[Bounds.Length + 1];

    /// <summary>The game threads' waits for a slot's previous copy: fills from memory at 0, zero fills at 1.</summary>
    private static readonly long[] GameWaitTicks = new long[2];
    private static readonly long[] GameWaits = new long[2];
    private static readonly object FileGate = new();

    [ThreadStatic]
    private static int _kind;

    [ThreadStatic]
    private static long _mark;

    private static long _frameGpuWaits;
    private static long _gpuWaits;
    private static long _frameWorstGame;
    private static long _lastFrameAt;
    private static long _frame = long.MinValue;
    private static StreamWriter? _file;

    /// <summary>Whether this thread is a game thread (not inside <see cref="As"/>): its fill holds the game's call.</summary>
    public static bool OnGameThread => _kind == Game;

    /// <summary>Opens the per-frame file of <c>--texture-upload-profile</c>.</summary>
    public static void WriteTo(string path)
    {
        lock (FileGate)
        {
            _file = new StreamWriter(path, append: false) { AutoFlush = true };
            var header = new StringBuilder("present,frame_ms,gpu_waits,game_worst_fill_ms");

            foreach (var kind in KindNames)
            {
                foreach (var stage in StageNames)
                {
                    header.Append(CultureInfo.InvariantCulture, $",{kind}_{stage.Replace(' ', '_')}_ms");
                }

                header.Append(CultureInfo.InvariantCulture, $",{kind}_mib");
            }

            _file.WriteLine(header.ToString());
        }
    }

    /// <summary>Runs <paramref name="work"/> counted as <paramref name="kind"/> on this thread.</summary>
    public static void As(int kind, Action work)
    {
        int before = _kind;
        _kind = kind;

        try
        {
            work();
        }
        finally
        {
            _kind = before;
        }
    }

    /// <summary>A fill starts on this thread: its stages count from now.</summary>
    public static long Begin()
    {
        _mark = Stopwatch.GetTimestamp();

        return _mark;
    }

    /// <summary>The stage that ran since the last mark of this thread ends now.</summary>
    public static void Mark(int stage)
    {
        long now = Stopwatch.GetTimestamp();
        Interlocked.Add(ref FrameTicks[(_kind * Stages) + stage], now - _mark);
        _mark = now;
    }

    /// <summary>An upload of <paramref name="bytes"/> (a whole fill, or a refresh's subresources) whose fill began at <paramref name="start"/> is done.</summary>
    public static void Filled(long start, ulong bytes)
    {
        Interlocked.Add(ref FrameBytes[_kind], (long)bytes);

        if (_kind != Game)
        {
            return;
        }

        long ticks = Stopwatch.GetTimestamp() - start;
        long worst = Interlocked.Read(ref _frameWorstGame);

        while (ticks > worst)
        {
            long seen = Interlocked.CompareExchange(ref _frameWorstGame, ticks, worst);

            if (seen == worst)
            {
                break;
            }

            worst = seen;
        }
    }

    /// <summary>Reading and hashing that began at <paramref name="start"/>.</summary>
    public static void AddRead(long start)
    {
        Interlocked.Add(ref FrameTicks[(_kind * Stages) + Read], Stopwatch.GetTimestamp() - start);
    }

    /// <summary>
    /// A fill on a game thread waited since <paramref name="start"/> for the copy that had its slot before: counted
    /// apart for zero fills and for fills from memory (which of the two a copy route off the graphics queue would spare).
    /// </summary>
    public static void Waited(bool zeros, long start)
    {
        if (_kind != Game)
        {
            return;
        }

        int index = 0;

        if (zeros)
        {
            index = 1;
        }

        Interlocked.Add(ref GameWaitTicks[index], Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref GameWaits[index]);
    }

    /// <summary>A game submission had its queue wait on the GPU for uploads still running.</summary>
    public static void GpuWait()
    {
        Interlocked.Increment(ref _frameGpuWaits);
    }

    /// <summary>A new frame (the present count): the last one's sums are counted and written.</summary>
    public static void Frame(long frame)
    {
        if (Interlocked.Exchange(ref _frame, frame) == frame)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Exchange(ref _lastFrameAt, now);
        var ticks = new long[FrameTicks.Length];

        for (int i = 0; i < ticks.Length; i++)
        {
            ticks[i] = Interlocked.Exchange(ref FrameTicks[i], 0);
            Interlocked.Add(ref TotalTicks[i], ticks[i]);
        }

        var bytes = new long[Kinds];

        for (int i = 0; i < Kinds; i++)
        {
            bytes[i] = Interlocked.Exchange(ref FrameBytes[i], 0);
            Interlocked.Add(ref TotalBytes[i], bytes[i]);
        }

        long waits = Interlocked.Exchange(ref _frameGpuWaits, 0);
        Interlocked.Add(ref _gpuWaits, waits);
        long worst = Interlocked.Exchange(ref _frameWorstGame, 0);
        Count(ticks);

        if (_file is not null && last != 0)
        {
            Write(frame - 1, Milliseconds(now - last), waits, Milliseconds(worst), ticks, bytes);
        }
    }

    /// <summary>The sample line's fragment: each kind's time by stage, the game threads' fill time a frame by bucket, the GPU waits.</summary>
    public static string Summary()
    {
        var kinds = new List<string>();

        for (int kind = 0; kind < Kinds; kind++)
        {
            var stages = new List<string>();

            for (int stage = 0; stage < Stages; stage++)
            {
                double ms = Milliseconds(Interlocked.Read(ref TotalTicks[(kind * Stages) + stage]));

                if (ms >= 1)
                {
                    stages.Add(string.Create(CultureInfo.InvariantCulture, $"{StageNames[stage]} {ms:F0}"));
                }
            }

            kinds.Add($"{KindNames[kind]} ({Interlocked.Read(ref TotalBytes[kind]) >> MebibyteShift} MiB uploaded) {string.Join(", ", stages)}");
        }

        var buckets = Bounds.Select(b => $"<{b}").Append($">={Bounds[^1]}").Select((label, i) => $"{label} {Interlocked.Read(ref GameFrames[i])}");
        string waits = string.Create(CultureInfo.InvariantCulture, $"game threads waited for a slot's previous copy: fills from memory {Interlocked.Read(ref GameWaits[0])} times, {Milliseconds(Interlocked.Read(ref GameWaitTicks[0])):F0} ms; zero fills {Interlocked.Read(ref GameWaits[1])} times, {Milliseconds(Interlocked.Read(ref GameWaitTicks[1])):F0} ms");

        return $"; texture fill ms by thread and stage: {string.Join("; ", kinds)}; game-thread fill ms a frame: {string.Join(", ", buckets)}; {waits}; {Interlocked.Read(ref _gpuWaits)} submissions waited on the GPU for uploads";
    }

    private static void Count(long[] ticks)
    {
        long game = 0;

        for (int stage = 0; stage < Stages; stage++)
        {
            game += ticks[(Game * Stages) + stage];
        }

        double ms = Milliseconds(game);
        int bucket = 0;

        while (bucket < Bounds.Length && ms >= Bounds[bucket])
        {
            bucket++;
        }

        Interlocked.Increment(ref GameFrames[bucket]);
    }

    private static void Write(long present, double frameMs, long waits, double worstGame, long[] ticks, long[] bytes)
    {
        var row = new StringBuilder();
        row.Append(CultureInfo.InvariantCulture, $"{present},{frameMs:F2},{waits},{worstGame:F2}");

        for (int kind = 0; kind < Kinds; kind++)
        {
            for (int stage = 0; stage < Stages; stage++)
            {
                row.Append(CultureInfo.InvariantCulture, $",{Milliseconds(ticks[(kind * Stages) + stage]):F2}");
            }

            row.Append(CultureInfo.InvariantCulture, $",{bytes[kind] >> MebibyteShift}");
        }

        lock (FileGate)
        {
            _file?.WriteLine(row.ToString());
        }
    }

    private static double Milliseconds(long ticks)
    {
        return ticks * MillisecondsPerSecond / Stopwatch.Frequency;
    }
}
