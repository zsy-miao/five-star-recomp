// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using Vortice.Direct3D12;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// <c>--gpu-timings</c>: how long the GPU spends in each pass of the game's frames (issue #40). A pass is a run of work
/// in one command list between render-target changes, a switch between draws and dispatches, or a change of compute
/// pipeline (each compute program is its own pass), or a split at a memory wait (the queue's wait between the list's segments is a
/// pass of its own, "(memory wait)"), named by its first
/// pipeline (<see cref="PassName"/>), though it holds every draw up to the next target change. <c>--gpu-timings-pipelines</c>
/// begins a run at every pipeline change too (in blocks of <see cref="PipelineQueriesPerBlock"/>) and adds the top
/// pipelines across all queues to the report. Each pass begins with a timestamp query and the list's Close ends the last; Close
/// resolves the list's block of <see cref="QueriesPerBlock"/> queries into a readback buffer. Each submission queues
/// the lists' passes with the queue fence value they end at, and a thread reads them once the fence passed (no wait
/// on the GPU): durations are summed per queue and pass, and <see cref="Report"/> prints them per frame with the
/// sample line, the 10 largest per queue and the queue's busy time. One query pair per pass, not per draw. Each
/// recording's span is also placed on the CPU clock (the queue's clock calibration), so the report adds how long any
/// queue had work in the time all queues' work spanned, and how long none had: what the per-queue sums cannot tell
/// when queues overlap or wait for each other (queue #1 busy 247-562 ms of 700-1600 ms frames).
/// </summary>
internal static unsafe class GpuTimings
{
    /// <summary>
    /// Query blocks in the ring, one per recording. The game records thousands of lists a second (2,048 blocks, each
    /// busy for 2 s, left most of the work at the Move around prompt untimed, which read as GPU idle time), so a block
    /// is free again once its list was reset and every submission of the recording was read (<see cref="Retire"/>).
    /// A recording without a block is counted and the boot ends with a warning (<see cref="Incomplete"/>).
    /// </summary>
    private const int Blocks = 16384;

    /// <summary>
    /// Queries per recording: up to 255 passes and the end; later boundaries extend the last pass. An indirect execution
    /// with its argument clamp takes two passes, so a list of a hundred of them fits.
    /// </summary>
    private const int QueriesPerBlock = 256;

    private const int Queries = Blocks * QueriesPerBlock;

    /// <summary>
    /// Queries per recording with <c>--gpu-timings-pipelines</c>, where every pipeline change begins a pass: a G-buffer
    /// list changes pipeline hundreds of times. The heap stays <see cref="Queries"/> long, in fewer blocks.
    /// </summary>
    private const int PipelineQueriesPerBlock = 1024;

    // Enough to price every superstep and group-wave program a scene runs, not only the heaviest.
    private const int PipelinesShown = 80;

    /// <summary>ID3D12GraphicsCommandList::EndQuery and ::ResolveQueryData; ID3D12CommandQueue::GetTimestampFrequency; ID3D12Fence::GetCompletedValue (d3d12.h).</summary>
    private const int EndQuerySlot = 53;
    private const int ResolveQueryDataSlot = 54;
    private const int TimestampFrequencySlot = 16;
    private const int ClockCalibrationSlot = 17;
    private const int CompletedValueSlot = 8;

    /// <summary>A queue's clock calibration is taken again after this long, so the GPU clock's drift stays small.</summary>
    private const long CalibrationMilliseconds = 1000;

    /// <summary>D3D12_QUERY_TYPE_TIMESTAMP.</summary>
    private const int TimestampQuery = 2;

    /// <summary>
    /// A block whose list was not reset (a list the game keeps and submits again with every present, or one it dropped)
    /// goes to a new recording this long after its last submission.
    /// </summary>
    private const long BusyMilliseconds = 2000;

    /// <summary>A list's block before its recording's first work, and that of a recording that found no free block.</summary>
    private const int NoBlockYet = -1;
    private const int NoBlock = -2;

    /// <summary>
    /// Blocks a new recording looks at. With 16, a boot left 5 of 378,076 recordings without a block once the loader's
    /// own lists took blocks too: lists not reset for a while hold theirs in a row.
    /// </summary>
    private const int TakeTries = 64;
    private const int CollectMilliseconds = 50;
    private const int PassesShown = 10;

    /// <summary>The name suffix of a recording's last pass when later passes had no query left and were added to it.</summary>
    private const string RestSuffix = " +rest";
    private const double MillisecondsPerSecond = 1000.0;

    /// <summary>A pipeline name is up to two programs joined by " + "; a program's name is sgd1_hash_t32_name_hash_Wrapped.</summary>
    private const int PipelineParts = 2;
    private const int PrefixParts = 3;
    private const int SuffixParts = 2;

    private const int Graphics = 1;
    private const int Compute = 2;
    private const int Waiting = 3;

    /// <summary>The pass name of the time between a list's segments (<see cref="Split"/>).</summary>
    private const string MemoryWaitPass = "(memory wait)";

    /// <summary>The pipeline slot of a pass that begins where a list splits at a memory wait.</summary>
    private static readonly nint MemoryWait = -1;

    /// <summary>The pass name of our argument clamp before an indirect execution (<see cref="IndirectClamp"/>).</summary>
    private const string IndirectClampPass = "loader:indirect-clamp";

    /// <summary>What a list records after a dispatch of <see cref="Each"/> up to its next work (barriers, copies, binds).</summary>
    private const string BetweenPass = "(between)";

    /// <summary>The pipeline slot of <see cref="IndirectClampPass"/>: pass it to <see cref="Work"/> before the clamp's dispatch.</summary>
    public static readonly nint IndirectClampPipeline = -2;

    /// <summary>The pipeline slot of what a list records after a dispatch of <see cref="Each"/> up to its next work.</summary>
    private static readonly nint Between = -3;

    /// <summary>
    /// The pipeline slots of the loader's own lists (<see cref="OwnBegin"/>): texture uploads from the CPU, textures
    /// detiled on the GPU, Map readbacks and depth-twin preludes; their passes are named <see cref="OwnPasses"/>.
    /// </summary>
    public static readonly nint UploadPass = -4;
    public static readonly nint DetilePass = -5;
    public static readonly nint ReadbackPass = -6;
    public static readonly nint PreludePass = -7;

    /// <summary>The numbers the loader's own queues take in the report and on the timeline; the game's count from 1.</summary>
    public const int UploadQueue = 101;
    public const int GameUploadQueue = 102;
    public const int ReadbackQueue = 103;
    public const int PreludeQueue = 104;

    private const int FirstOwnPass = 4;

    private static readonly string[] OwnPasses = ["loader:texture-upload", "loader:texture-detile", "loader:map-readback", "loader:depth-twin-prelude", "(copies)"];

    /// <summary>The pipeline slot of a recording's copies before its first draw or dispatch (<see cref="Copy"/>).</summary>
    private static readonly nint CopiesPass = -8;

    private static readonly ConcurrentDictionary<nint, bool> EachPipelines = new();

    /// <summary>Per first pipeline, the recordings that found no block (<see cref="NoteUntimed"/>).</summary>
    private static readonly ConcurrentDictionary<nint, int> UntimedFirst = new();

    private static readonly ConcurrentDictionary<nint, ListTimes> Lists = new();
    private static readonly ConcurrentQueue<Submission> Submitted = new();
    private static readonly ConcurrentDictionary<nint, QueueClock> Clocks = new();
    private static readonly List<(long Start, long End)> Spans = [];
    private static readonly Dictionary<(int Queue, string Pass), double> PassMilliseconds = [];
    private static readonly Dictionary<int, double> QueueBusy = [];
    private static readonly object Gate = new();

    /// <summary>Held by the one caller reading submissions (<see cref="CollectNow"/>), outside <see cref="Gate"/>.</summary>
    private static readonly object Reading = new();

    /// <summary>Per block the recording that holds it (a number no other recording has), 0 when free.</summary>
    private static readonly long[] Owners = new long[Blocks];
    private static readonly long[] LastUse = new long[Blocks];
    private static bool _enabled;
    private static ID3D12QueryHeap? _heap;
    private static ID3D12Resource? _readback;
    private static ulong* _values;
    private static int _next;
    private static long _recordings;
    private static long _untimed;
    private static long _stale;
    private static long _unordered;
    private static long _overflowed;

    /// <summary>Since the device was attached: the recordings read into the sums, and those that got no timings.</summary>
    private static long _timed;
    private static long _missed;
    private static long _reportedPresents;
    private static int _collecting;
    private static bool _perPipeline;
    private static int _perBlock = QueriesPerBlock;
    private static int _blocks = Blocks;
    private static readonly Dictionary<string, double> PipelineMilliseconds = [];

    /// <summary>How many runs (stretches of one pipeline's work between two timestamps) each pipeline's time is summed over.</summary>
    private static readonly Dictionary<string, long> PipelineRuns = [];

    /// <summary>The name of a desktop pipeline (<see cref="QueueProgress.PipelineName"/>); replaced in tests.</summary>
    public static Func<nint, string> Name { get; set; } = QueueProgress.PipelineName;

    /// <summary>
    /// <c>--gpu-timings-each &lt;text&gt;</c>: each dispatch of a pipeline whose name holds the text is a pass of its own,
    /// and what follows it up to the next work a "(between)" pass; null when off.
    /// </summary>
    public static string? Each { get; set; }

    /// <summary>Whether a device has the queries.</summary>
    public static bool Active => _heap is not null;

    /// <summary>The recordings read into the sums since the device was attached.</summary>
    public static long Timed => Interlocked.Read(ref _timed);

    /// <summary>
    /// The recordings that got no timings since the device was attached: no free block, a block taken by another
    /// recording before the read, or timestamps out of order. Their GPU time is in no sum and reads as idle time.
    /// </summary>
    public static long Missed => Interlocked.Read(ref _missed);

    /// <summary>The warning a boot ends with when recordings got no timings; null when every one was timed.</summary>
    public static string? Incomplete
    {
        get
        {
            long missed = Missed;

            if (missed == 0)
            {
                return null;
            }

            string first = string.Join(", ", UntimedFirst.OrderByDescending(entry => entry.Value).Take(PassesShown).Select(entry => $"{Named(entry.Key)} x{entry.Value}"));

            return string.Create(CultureInfo.InvariantCulture, $"[gpu] timings incomplete: {missed} recordings got no timings ({Timed} did): no free block, a block reused before it was read, or timestamps out of order. Every GPU time of this boot is a lower bound, and the missing work reads as idle time. Without a block, by first pipeline: {first}");
        }
    }

    /// <summary>Turns the timings on (or leaves them off) for the device created next.</summary>
    public static void Enable(bool enabled, bool perPipeline = false)
    {
        _enabled = enabled;
        _perPipeline = perPipeline;
        _perBlock = perPipeline ? PipelineQueriesPerBlock : QueriesPerBlock;
        _blocks = Queries / _perBlock;
    }

    /// <summary>What one timestamp times: a pass, or with <c>--gpu-timings-pipelines</c> a run of one pipeline's work.</summary>
    private static string Unit
    {
        get
        {
            if (_perPipeline)
            {
                return "pipeline run";
            }

            return "pass";
        }
    }

    /// <summary>After device creation: the query heap, the readback buffer and the collecting thread, when enabled.</summary>
    public static void Attach(nint device, LoaderLog? log)
    {
        if (!_enabled || _heap is not null)
        {
            return;
        }

        Marshal.AddRef(device);
        using var desktop = new ID3D12Device(device);
        _heap = desktop.CreateQueryHeap<ID3D12QueryHeap>(new QueryHeapDescription(QueryHeapType.Timestamp, Queries));
        _readback = desktop.CreateCommittedResource(new HeapProperties(HeapType.Readback), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(Queries * sizeof(ulong)), ResourceStates.CopyDest);
        void* data;
        _readback.Map(0, null, &data).CheckError();

        _values = (ulong*)data;
        WorkShapes.Attach(desktop);

        if (Interlocked.Exchange(ref _collecting, 1) == 0)
        {
            new Thread(Collect) { IsBackground = true, Name = "fivestar gpu timings" }.Start();
        }

        log?.Info($"  [gpu] timings on: a timestamp per {Unit} in {_blocks} blocks of {_perBlock}, read {CollectMilliseconds} ms after their fence");
    }

    /// <summary>
    /// Drops the queries and every list's state (tests: another device must not record into this heap), once the
    /// collecting thread is between two rounds: it reads the readback buffer and asks the submissions' fences.
    /// </summary>
    public static void Detach()
    {
        lock (Reading)
        {
            lock (Gate)
            {
                _enabled = false;
                _heap?.Dispose();
                _readback?.Dispose();
                _heap = null;
                _readback = null;
                _values = null;

                Lists.Clear();
                Submitted.Clear();
                Clocks.Clear();
                Forget();

                WorkShapes.Detach();
            }
        }
    }

    /// <summary>Empties the sums, the blocks' owners and the counts.</summary>
    private static void Forget()
    {
        PassMilliseconds.Clear();
        PipelineMilliseconds.Clear();
        PipelineRuns.Clear();
        QueueBusy.Clear();
        Spans.Clear();

        Array.Clear(Owners);
        Array.Clear(LastUse);
        UntimedFirst.Clear();

        _untimed = 0;
        _stale = 0;
        _unordered = 0;
        _overflowed = 0;
        _timed = 0;
        _missed = 0;

        // The next report's frames count from its own presents, not from an earlier device's.
        _reportedPresents = 0;
    }

    /// <summary>At Reset: the list's last recording gives its block back, and the next takes a new one at its first work.</summary>
    [HotPath]
    public static void Reset(nint list)
    {
        if (_heap is not null && Lists.TryGetValue(list, out var times))
        {
            Retire(times);
            times.Start();
        }
    }

    /// <summary>
    /// A reset list cannot submit its last recording again, so that recording's block is free once every submission
    /// of it was read: here when none is pending (or it never closed), else at the read (<see cref="CollectNow"/>).
    /// Until the reset the block stays the recording's: the game submits some lists again without recording them anew,
    /// and such a list would write its timestamps into another recording's block.
    /// </summary>
    [HotPath]
    private static void Retire(ListTimes times)
    {
        var closed = times.Closed;

        if (closed is null)
        {
            Free(times.Block, times.Owner);

            return;
        }

        // Exchange and Decrement are full barriers: this thread or the reading one sees both conditions met.
        Interlocked.Exchange(ref closed.Retired, 1);

        if (Volatile.Read(ref closed.Pending) == 0)
        {
            Free(closed.Block, closed.Owner);
        }
    }

    /// <summary>Frees <paramref name="block"/> when recording <paramref name="owner"/> still holds it.</summary>
    [HotPath]
    private static void Free(int block, long owner)
    {
        if (block >= 0)
        {
            Interlocked.CompareExchange(ref Owners[block], 0, owner);
        }
    }

    /// <summary>
    /// A list of the loader's own (no wrapper, so no hook here sees it), where its recording starts: one pass named by
    /// <paramref name="what"/> up to <see cref="OwnEnd"/>. The loader's queues share the GPU with the game's: untimed,
    /// their work showed only as the game's passes taking longer.
    /// </summary>
    public static void OwnBegin(nint list, nint what)
    {
        if (_heap is not null)
        {
            Reset(list);
            Work(list, list, compute: true, what);
        }
    }

    /// <summary>Before the Close of a list begun with <see cref="OwnBegin"/>.</summary>
    public static void OwnEnd(nint list)
    {
        BeforeClose(list, list);
    }

    /// <summary>After such a list ran on the loader's queue <paramref name="number"/>, which then signalled <paramref name="value"/> on <paramref name="fence"/>.</summary>
    public static void OwnExecuted(int number, nint queue, nint fence, ulong value, nint list)
    {
        Executed(number, queue, fence, value, new ReadOnlySpan<nint>(in list));
    }

    /// <summary>
    /// Before a copy recorded into <paramref name="desktop"/>: in a recording without work so far the copies are a pass
    /// of their own, "(copies)", up to its first draw or dispatch or its Close. A list of copies only had no timestamp
    /// at all, and its GPU time showed nowhere but in the passes other queues had open.
    /// </summary>
    [HotPath]
    public static void Copy(nint list, nint desktop)
    {
        if (_heap is null)
        {
            return;
        }

        var times = Times(list);

        if (times.Used == 1 && times.Pipelines[0] == CopiesPass && times.Kind == Waiting)
        {
            times.Works[0]++;

            return;
        }

        if (times.Used != 0 || times.Block == NoBlock || (times.Block < 0 && !Take(times)))
        {
            NoteUntimed(times, CopiesPass);

            return;
        }

        EndQuery(desktop, times.Block * _perBlock);
        times.Pipelines[0] = CopiesPass;
        times.Works[0] = 1;
        times.Used = 1;
        times.Kind = Waiting;
        times.Boundary = true;
    }

    /// <summary>OMSetRenderTargets: the next work begins a pass.</summary>
    [HotPath]
    public static void Targets(nint list)
    {
        if (_heap is not null && Lists.TryGetValue(list, out var times))
        {
            times.Boundary = true;
        }
    }

    /// <summary>Before a draw, dispatch or ExecuteIndirect recorded into <paramref name="desktop"/>: a timestamp when it begins a pass.</summary>
    [HotPath]
    public static void Work(nint list, nint desktop, bool compute, nint pipeline)
    {
        if (_heap is null)
        {
            return;
        }

        var times = Times(list);
        int kind = compute ? Compute : Graphics;

        // A recording that found no block is counted once, with its first pipeline, and stays untimed as a whole.
        if (times.Block < 0 && (times.Block == NoBlock || !Take(times)))
        {
            NoteUntimed(times, pipeline);

            return;
        }

        bool switches = times.Used == 0 || Switches(times, kind, pipeline) || IsEach(pipeline);

        if (!switches)
        {
            times.Works[times.Used - 1]++;

            return;
        }

        // Past the block's last pass, later work extends it: its name says so (Overflow).
        if (times.Used == _perBlock - 1)
        {
            times.Overflow = true;
            times.Works[times.Used - 1]++;

            return;
        }

        EndQuery(desktop, (times.Block * _perBlock) + times.Used);
        times.Pipelines[times.Used] = pipeline;
        times.Works[times.Used] = 1;
        times.Used++;
        times.Kind = kind;
        times.Boundary = false;
    }

    /// <summary>
    /// After a dispatch of <paramref name="groups"/> thread groups recorded into <paramref name="desktop"/>: a dispatch of
    /// <see cref="Each"/> ends its pass there, which counts its groups instead of its works.
    /// </summary>
    [HotPath]
    public static void AfterWork(nint list, nint desktop, nint pipeline, uint groups)
    {
        if (_heap is null || Each is null || !IsEach(pipeline) || !Lists.TryGetValue(list, out var times) || times.Block < 0 || times.Used == 0 || times.Used == _perBlock - 1)
        {
            return;
        }

        times.Works[times.Used - 1] = (int)groups;

        EndQuery(desktop, (times.Block * _perBlock) + times.Used);
        times.Pipelines[times.Used] = Between;
        times.Works[times.Used] = 0;
        times.Used++;
        times.Kind = Waiting;
        times.Boundary = true;
    }

    /// <summary>The first pipeline of a recording that just found no block, for <see cref="Incomplete"/>: once a recording.</summary>
    private static void NoteUntimed(ListTimes times, nint pipeline)
    {
        if (times.Block == NoBlock && !times.Noted)
        {
            times.Noted = true;
            UntimedFirst.AddOrUpdate(pipeline, 1, static (_, count) => count + 1);
        }
    }

    /// <summary>Whether <paramref name="pipeline"/>'s name holds <see cref="Each"/>.</summary>
    private static bool IsEach(nint pipeline)
    {
        string? each = Each;

        if (each is null || pipeline <= 0)
        {
            return false;
        }

        return EachPipelines.GetOrAdd(pipeline, static (key, text) => Name(key).Contains(text, StringComparison.Ordinal), each);
    }

    /// <summary>
    /// <c>ListSplits.Split</c>, before the segment <paramref name="desktop"/> of <paramref name="list"/> closes at a
    /// memory wait: the current pass ends there and a "(memory wait)" pass begins, which the next work ends. The queue
    /// waits between the segments, so that time is the wait's (and the barriers around it), not the last timed pass's:
    /// with the scattering passes skipped, a screen-probe pass took a wait's 250 ms or more this way. Nothing
    /// when no pass began yet in this recording.
    /// </summary>
    [HotPath]
    public static void Split(nint list, nint desktop)
    {
        if (_heap is null || !Lists.TryGetValue(list, out var times) || times.Block < 0 || times.Used == 0)
        {
            return;
        }

        if (times.Used == _perBlock - 1)
        {
            times.Overflow = true;

            return;
        }

        EndQuery(desktop, (times.Block * _perBlock) + times.Used);
        times.Pipelines[times.Used] = MemoryWait;
        times.Works[times.Used] = 0;
        times.Used++;
        times.Kind = Waiting;
        times.Boundary = true;
    }

    /// <summary>
    /// Whether work of <paramref name="kind"/> with <paramref name="pipeline"/> ends the list's current pass: new targets,
    /// a draw/dispatch switch, or another compute pipeline (a run of dispatches would otherwise all count under its first
    /// program, as a cheap clear ahead of a frame's compute work did).
    /// </summary>
    private static bool Switches(ListTimes times, int kind, nint pipeline)
    {
        return times.Boundary || kind != times.Kind || ((kind == Compute || _perPipeline) && pipeline != times.Pipelines[times.Used - 1]);
    }

    /// <summary>At Close, before the desktop Close: the end timestamp and the resolve of the list's block.</summary>
    [HotPath]
    public static void BeforeClose(nint list, nint desktop)
    {
        if (_heap is null || !Lists.TryGetValue(list, out var times) || times.Used == 0 || times.Block < 0)
        {
            return;
        }

        int first = times.Block * _perBlock;
        EndQuery(desktop, first + times.Used);
        var resolve = (delegate* unmanaged<nint, nint, int, uint, uint, nint, ulong, void>)ComObject.Slot(desktop, ResolveQueryDataSlot);
        resolve(desktop, _heap.NativePointer, TimestampQuery, (uint)first, (uint)times.Used + 1, _readback!.NativePointer, (ulong)first * sizeof(ulong));
        Freeze(times);
    }

    /// <summary>The list's timing state, made at its first work.</summary>
    private static ListTimes Times(nint list)
    {
        return Lists.GetOrAdd(list, static _ => new ListTimes());
    }

    /// <summary>What the recording's Close resolved: its block and owner number, and each pass's first pipeline.</summary>
    private static void Freeze(ListTimes times)
    {
        times.Closed = new ClosedRecording(times.Block, times.Owner, times.Pipelines[..times.Used], times.Works[..times.Used], times.Overflow);
    }

    /// <summary>
    /// After a submission on a queue (number <paramref name="number"/>, desktop queue
    /// <paramref name="desktopQueue"/>): its lists' passes are read once <paramref name="fence"/> reaches <paramref name="value"/>.
    /// </summary>
    [HotPath]
    public static void Executed(int number, nint desktopQueue, nint fence, ulong value, ReadOnlySpan<nint> lists)
    {
        if (_heap is null)
        {
            return;
        }

        var clock = Clock(desktopQueue);
        long now = Environment.TickCount64;

        foreach (nint list in lists)
        {
            if (Lists.TryGetValue(list, out var times) && times.Closed is not null)
            {
                Interlocked.Increment(ref times.Closed.Pending);
                Volatile.Write(ref LastUse[times.Closed.Block], now);
                Submitted.Enqueue(new Submission(number, clock, fence, value, times.Closed));
            }
        }
    }

    /// <summary>
    /// "gpu over N frames: queue #1 busy X ms/frame: pass A ms, ...; ..." for the passes read since the last report,
    /// per frame of <paramref name="presents"/> (the presents so far); then starts over.
    /// </summary>
    public static string Report(long presents)
    {
        long frames = Math.Max(1, presents - Interlocked.Exchange(ref _reportedPresents, presents));
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"gpu over {frames} frames");
        var shownPasses = new HashSet<string>(StringComparer.Ordinal);

        lock (Gate)
        {
            string separator = ": ";

            foreach (var queue in QueueBusy.Keys.Order())
            {
                var passes = PassMilliseconds.Where(entry => entry.Key.Queue == queue).OrderByDescending(entry => entry.Value).Take(PassesShown).ToList();
                shownPasses.UnionWith(passes.Select(entry => entry.Key.Pass));
                string shown = string.Join(", ", passes.Select(entry => string.Create(CultureInfo.InvariantCulture, $"{entry.Key.Pass} {entry.Value / frames:F2} ms")));
                text.Append(CultureInfo.InvariantCulture, $"{separator}queue #{queue} busy {QueueBusy[queue] / frames:F2} ms/frame ({PassesLabel}: {shown})");
                separator = "; ";
            }

            if (_perPipeline)
            {
                var top = PipelineMilliseconds.OrderByDescending(entry => entry.Value).Take(PipelinesShown).ToList();
                string pipelines = string.Join(", ", top.Select(entry => string.Create(CultureInfo.InvariantCulture, $"{entry.Key} {entry.Value / frames:F2} ms in {(double)PipelineRuns.GetValueOrDefault(entry.Key) / frames:F1} runs")));
                double others = PipelineMilliseconds.Values.Sum() - top.Sum(entry => entry.Value);
                long otherRuns = PipelineRuns.Values.Sum() - top.Sum(entry => PipelineRuns.GetValueOrDefault(entry.Key));
                text.Append(CultureInfo.InvariantCulture, $"; top pipelines, all queues: {pipelines}; the other {Math.Max(0, PipelineMilliseconds.Count - top.Count)} pipelines {others / frames:F2} ms in {(double)otherRuns / frames:F1} runs");

                PipelineMilliseconds.Clear();
                PipelineRuns.Clear();
            }

            var (busy, spanned) = Union(Spans);
            text.Append(CultureInfo.InvariantCulture, $"; all queues: some queue busy {CpuMilliseconds(busy) / frames:F2} of the {CpuMilliseconds(spanned) / frames:F2} ms/frame their work spanned, none {CpuMilliseconds(spanned - busy) / frames:F2}");

            PassMilliseconds.Clear();
            QueueBusy.Clear();
            Spans.Clear();
        }

        text.Append(WorkShapes.Report(frames, shownPasses, Named));
        text.Append(Gaps());

        return text.ToString();
    }

    /// <summary>
    /// The end of a report: the recordings since the last one that got no timings, by cause, and those with more passes
    /// than a block holds. With any untimed the report says that its times are lower bounds.
    /// </summary>
    private static string Gaps()
    {
        long untimed = Interlocked.Exchange(ref _untimed, 0);
        long stale = Interlocked.Exchange(ref _stale, 0);
        long unordered = Interlocked.Exchange(ref _unordered, 0);
        long overflowed = Interlocked.Exchange(ref _overflowed, 0);

        string text = string.Create(CultureInfo.InvariantCulture, $"; {untimed} recordings without a free block, {stale} read after their block was reused, {unordered} with timestamps out of order, {overflowed} with more than {_perBlock - 1} passes (the last named \"{RestSuffix.Trim()}\" holds the rest)");

        if (untimed + stale + unordered > 0)
        {
            text += "; NOT EVERY RECORDING WAS TIMED: these times are lower bounds";
        }

        return text;
    }

    /// <summary>
    /// A pass by its first pipeline: the first program's name without the container prefix (sgd1_hash_t32_) and the
    /// hash suffix (_hash_Wrapped), e.g. "meshlet_culling~CS_BatchCullPreSkinnedMeshlets" or "PS_DeferredPedTexturedNC".
    /// </summary>
    public static string PassName(string pipeline)
    {
        string first = pipeline.Split(" + ", PipelineParts)[0];
        string[] parts = first.Split('_');
        int start = 0;
        int end = parts.Length;

        if (parts.Length > PrefixParts && parts[0].StartsWith("sgd", StringComparison.Ordinal))
        {
            start = PrefixParts;
        }

        if (end - start > SuffixParts && parts[end - 1] == "Wrapped")
        {
            end -= SuffixParts;
        }

        return string.Join('_', parts[start..end]);
    }

    /// <summary>
    /// Reads every submission whose fence passed (the collecting thread, or a test). One caller at a time, so when it
    /// returns no other thread still holds a submission it took from the queue.
    /// </summary>
    public static void CollectNow()
    {
        lock (Reading)
        {
            int count = Submitted.Count;

            for (int i = 0; i < count && Submitted.TryDequeue(out var submission); i++)
            {
                ReadIfDone(submission);
            }
        }
    }

    /// <summary>Reads <paramref name="submission"/> when its fence passed, queues it again when not, drops it when the device is gone.</summary>
    private static void ReadIfDone(Submission submission)
    {
        ulong completed = ((delegate* unmanaged<nint, ulong>)ComObject.Slot(submission.Fence, CompletedValueSlot))(submission.Fence);

        if (completed == ulong.MaxValue)
        {
            return;
        }

        if (completed < submission.Value)
        {
            Submitted.Enqueue(submission);

            return;
        }

        Read(submission);
        var recording = submission.Recording;

        // The last pending read of a recording whose list was reset since: its block is free (Retire).
        if (Interlocked.Decrement(ref recording.Pending) == 0 && Volatile.Read(ref recording.Retired) != 0)
        {
            Free(recording.Block, recording.Owner);
        }
    }

    private static void Collect()
    {
        while (true)
        {
            Thread.Sleep(CollectMilliseconds);
            CollectNow();
        }
    }

    /// <summary>The passes of one finished submission into the sums; none when its block went to a newer recording.</summary>
    private static void Read(Submission submission)
    {
        var recording = submission.Recording;

        if (Volatile.Read(ref Owners[recording.Block]) != recording.Owner || submission.Clock.Frequency == 0)
        {
            Interlocked.Increment(ref _stale);
            Interlocked.Increment(ref _missed);

            return;
        }

        if (_values == null)
        {
            return;
        }

        ulong* values = _values + (recording.Block * _perBlock);
        int passes = recording.Pipelines.Length;

        if (!Ordered(values, passes))
        {
            Interlocked.Increment(ref _unordered);
            Interlocked.Increment(ref _missed);

            return;
        }

        Interlocked.Increment(ref _timed);

        if (recording.Overflow)
        {
            Interlocked.Increment(ref _overflowed);
        }

        lock (Gate)
        {
            Sum(submission, values);
        }
    }

    /// <summary>Under the gate: each pass of a read submission into the sums, its span into the queues' busy time.</summary>
    private static void Sum(Submission submission, ulong* values)
    {
        var recording = submission.Recording;
        int passes = recording.Pipelines.Length;

        for (int i = 0; i < passes; i++)
        {
            string pass = Named(recording.Pipelines[i]);

            if (recording.Overflow && i == passes - 1)
            {
                pass += RestSuffix;
            }

            var key = (submission.Queue, pass);
            double milliseconds = Milliseconds(values[i + 1] - values[i], submission.Clock.Frequency);
            PassMilliseconds[key] = PassMilliseconds.GetValueOrDefault(key) + milliseconds;

            if (_perPipeline)
            {
                string pipeline = PipelineLabel(recording.Pipelines[i]);
                PipelineMilliseconds[pipeline] = PipelineMilliseconds.GetValueOrDefault(pipeline) + milliseconds;
                PipelineRuns[pipeline] = PipelineRuns.GetValueOrDefault(pipeline) + 1;
            }
        }

        Timeline(submission, values);
        QueueBusy[submission.Queue] = QueueBusy.GetValueOrDefault(submission.Queue) + Milliseconds(values[passes] - values[0], submission.Clock.Frequency);
        Spans.Add((submission.Clock.ToCpu(values[0]), submission.Clock.ToCpu(values[passes])));
    }

    /// <summary>Whether a block holds a timestamp for each of its passes and their end, none earlier than the one before it.</summary>
    private static bool Ordered(ulong* values, int passes)
    {
        for (int i = 0; i < passes; i++)
        {
            if (values[i + 1] < values[i] || values[i] == 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A read submission's passes on <see cref="FrameTimeline"/>'s queue track, when they fall in its window.</summary>
    private static void Timeline(Submission submission, ulong* values)
    {
        var recording = submission.Recording;

        for (int i = 0; i < recording.Pipelines.Length; i++)
        {
            var (begin, end) = (submission.Clock.ToCpu(values[i]), submission.Clock.ToCpu(values[i + 1]));

            if (FrameTimeline.Wants(begin, end))
            {
                FrameTimeline.Pass(submission.Queue, begin, end, PipelineLabel(recording.Pipelines[i]), recording.Works[i]);
            }
        }
    }

    /// <summary>
    /// What the per-queue list names: whole passes by their first pipeline (they hold every draw up to the next target
    /// change, so a G-buffer pass reads as one program), or with <c>--gpu-timings-pipelines</c> runs of one pipeline,
    /// summed by the first program's name.
    /// </summary>
    private static string PassesLabel
    {
        get
        {
            if (_perPipeline)
            {
                return "pipeline runs by first program";
            }

            return "passes (all work up to the next target change), named by their first pipeline";
        }
    }

    /// <summary>A pipeline's label in the top-pipelines list: each program's short name (<see cref="PassName"/>), joined by " + ".</summary>
    private static string PipelineLabel(nint pipeline)
    {
        if (pipeline < 0)
        {
            return Named(pipeline);
        }

        return string.Join(" + ", Name(pipeline).Split(" + ").Select(PassName));
    }

    /// <summary>A pass's name: the memory wait's and the argument clamp's own, else by its first pipeline.</summary>
    private static string Named(nint pipeline)
    {
        if (pipeline == MemoryWait)
        {
            return MemoryWaitPass;
        }

        if (pipeline == IndirectClampPipeline)
        {
            return IndirectClampPass;
        }

        if (pipeline == Between)
        {
            return BetweenPass;
        }

        int own = (int)(-pipeline) - FirstOwnPass;

        if (own >= 0 && own < OwnPasses.Length)
        {
            return OwnPasses[own];
        }

        return PassName(Name(pipeline));
    }

    private static double Milliseconds(ulong ticks, ulong frequency)
    {
        return ticks * MillisecondsPerSecond / frequency;
    }

    /// <summary>
    /// The next block that is free, or whose recording was last submitted <see cref="BusyMilliseconds"/> ago, for a new
    /// recording; false when none of the next few is, which counts the recording as untimed.
    /// </summary>
    private static bool Take(ListTimes times)
    {
        long now = Environment.TickCount64;
        long owner = Interlocked.Increment(ref _recordings);

        for (int i = 0; i < TakeTries; i++)
        {
            int block = (int)((uint)Interlocked.Increment(ref _next) % _blocks);
            long held = Volatile.Read(ref Owners[block]);

            if (held != 0 && now - Volatile.Read(ref LastUse[block]) < BusyMilliseconds)
            {
                continue;
            }

            if (Interlocked.CompareExchange(ref Owners[block], owner, held) != held)
            {
                continue;
            }

            Volatile.Write(ref LastUse[block], now);
            times.Block = block;
            times.Owner = owner;

            return true;
        }

        times.Block = NoBlock;
        Interlocked.Increment(ref _untimed);
        Interlocked.Increment(ref _missed);

        return false;
    }

    private static void EndQuery(nint desktop, int index)
    {
        ((delegate* unmanaged<nint, nint, int, uint, void>)ComObject.Slot(desktop, EndQuerySlot))(desktop, _heap!.NativePointer, TimestampQuery, (uint)index);
    }

    /// <summary>
    /// The queue's timestamp frequency and a clock calibration (a GPU timestamp and the CPU's QueryPerformanceCounter at
    /// the same moment), taken again once older than <see cref="CalibrationMilliseconds"/>; frequency 0 when the queue
    /// has no timestamps (a copy queue without them).
    /// </summary>
    private static QueueClock Clock(nint queue)
    {
        long now = Environment.TickCount64;

        if (Clocks.TryGetValue(queue, out var clock) && now - clock.Taken < CalibrationMilliseconds)
        {
            return clock;
        }

        ulong frequency = 0;
        ulong gpu = 0;
        ulong cpu = 0;
        _ = ((delegate* unmanaged<nint, ulong*, int>)ComObject.Slot(queue, TimestampFrequencySlot))(queue, &frequency);
        _ = ((delegate* unmanaged<nint, ulong*, ulong*, int>)ComObject.Slot(queue, ClockCalibrationSlot))(queue, &gpu, &cpu);

        clock = new QueueClock(frequency, gpu, (long)cpu, now);
        Clocks[queue] = clock;

        return clock;
    }

    /// <summary>The time some span covers, and the time from the first start to the last end, in CPU ticks.</summary>
    internal static (long Busy, long Spanned) Union(List<(long Start, long End)> spans)
    {
        if (spans.Count == 0)
        {
            return (0, 0);
        }

        spans.Sort();
        long busy = 0;
        long first = spans[0].Start;
        var (start, end) = spans[0];

        foreach (var span in spans)
        {
            if (span.Start > end)
            {
                busy += end - start;
                (start, end) = span;
            }
            else if (span.End > end)
            {
                end = span.End;
            }
        }

        busy += end - start;

        return (busy, end - first);
    }

    private static double CpuMilliseconds(long ticks)
    {
        return ticks * MillisecondsPerSecond / System.Diagnostics.Stopwatch.Frequency;
    }

    /// <summary>One list's timing state: its block, the passes it began, and what its last Close resolved.</summary>
    private sealed class ListTimes
    {
        public int Block = NoBlockYet;
        public long Owner;
        public bool Noted;
        public int Used;
        public int Kind;
        public bool Boundary;
        public bool Overflow;
        public ClosedRecording? Closed;

        public nint[] Pipelines { get; } = new nint[PipelineQueriesPerBlock];

        /// <summary>The draws, dispatches and ExecuteIndirects of each pass.</summary>
        public int[] Works { get; } = new int[PipelineQueriesPerBlock];

        /// <summary>A new recording: a new block at its first work.</summary>
        public void Start()
        {
            Block = NoBlockYet;
            Owner = 0;
            Noted = false;

            Used = 0;
            Kind = 0;
            Boundary = false;
            Overflow = false;
            Closed = null;
        }
    }

    /// <summary>A closed recording's block (and its owner number there), the first pipeline of each pass, and whether its last pass holds the work past the block's passes.</summary>
    private sealed record ClosedRecording(int Block, long Owner, nint[] Pipelines, int[] Works, bool Overflow)
    {
        /// <summary>Submissions of the recording not read yet.</summary>
        public int Pending;

        /// <summary>1 once the list was reset: no further submission of the recording.</summary>
        public int Retired;
    }

    private readonly record struct Submission(int Queue, QueueClock Clock, nint Fence, ulong Value, ClosedRecording Recording);

    /// <summary>A queue's timestamp frequency, a GPU timestamp and the CPU's QueryPerformanceCounter then, and when it was taken.</summary>
    private readonly record struct QueueClock(ulong Frequency, ulong Gpu, long Cpu, long Taken)
    {
        /// <summary>A GPU timestamp of this queue on the CPU's clock.</summary>
        public long ToCpu(ulong timestamp)
        {
            double seconds = ((long)timestamp - (long)Gpu) / (double)Frequency;

            return Cpu + (long)(seconds * System.Diagnostics.Stopwatch.Frequency);
        }
    }
}
