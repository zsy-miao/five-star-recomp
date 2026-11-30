// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using Vortice.Direct3D12;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The timestamps of Write64BitValueBottomOfPipeX (list slot 72 with flags 1 or 2, <see cref="BottomOfPipeWrites"/>):
/// the console writes its GPU or system clock into the cell when the list's earlier work is done. Here each becomes a
/// desktop timestamp query, resolved by the same list into a readback buffer of the shim's; once the queue's fence
/// has passed the submission, the tick is turned into the console's 100 MHz clock (through the queue's frequency and
/// clock calibration, so it stays on one line with QueryPerformanceCounter, which the game mixes it with) and written
/// to the cell from the CPU. A value taken from the CPU clock when the list is recorded says the work was done before
/// it ran, and a clock read when the fence passes would give every timestamp of a list the same value.
/// </summary>
internal static unsafe class GpuTimestamps
{
    /// <summary>Queries in flight at most; the game writes a few dozen timestamps a frame.</summary>
    public const int Queries = 16384;

    /// <summary>The console GPU's timestamp frequency.</summary>
    public const long ConsoleTicksPerSecond = 100_000_000;

    /// <summary>ID3D12GraphicsCommandList::EndQuery and ::ResolveQueryData; ID3D12CommandQueue::GetTimestampFrequency and ::GetClockCalibration; ID3D12Fence::SetEventOnCompletion (d3d12.h).</summary>
    private const int EndQuerySlot = 53;
    private const int ResolveQueryDataSlot = 54;
    private const int TimestampFrequencySlot = 16;
    private const int ClockCalibrationSlot = 17;
    private const int GetCompletedValueSlot = 8;
    private const int SetEventOnCompletionSlot = 9;

    /// <summary>D3D12_QUERY_TYPE_TIMESTAMP.</summary>
    private const int TimestampQuery = 2;

    /// <summary>ID3D12CommandList::GetType, and D3D12_COMMAND_LIST_TYPE_COPY: a copy list takes no timestamp query.</summary>
    private const int GetTypeSlot = 8;
    private const int CopyList = 3;

    private const long CalibrationMilliseconds = 1000;

    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<nint, ListStamps> Lists = new();
    private static readonly ConcurrentDictionary<nint, QueueClock> Clocks = new();

    private static ID3D12QueryHeap? _heap;
    private static ID3D12Resource? _readback;
    private static ulong* _values;
    private static long _next;
    private static long _queried;
    private static long _landed;
    private static long _unreadable;
    private static int _pending;

    /// <summary>Timestamps recorded as queries, and written to their cells after the GPU ran them.</summary>
    public static (long Queried, long Landed, long Unreadable) Counts => (Interlocked.Read(ref _queried), Interlocked.Read(ref _landed), Interlocked.Read(ref _unreadable));

    /// <summary>Off with <c>--cpu-timestamps</c>: the timestamps are the CPU clock at recording, as before.</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>After device creation: the query heap and the readback buffer the timestamps resolve into.</summary>
    public static void Attach(nint device, LoaderLog? log)
    {
        if (!Enabled)
        {
            return;
        }

        try
        {
            Create(device);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Detach();
            log?.Warn($"[d3d12_xs] no timestamp queries ({exception.GetType().Name}: {exception.Message}): bottom-of-pipe timestamps are the CPU clock at recording");

            return;
        }

        log?.Info($"  [d3d12_xs] bottom-of-pipe timestamps are GPU timestamp queries ({Queries} in flight at most), written to their cells once the queue's fence has passed them");
    }

    private static void Create(nint device)
    {
        lock (Gate)
        {
            Detach();
            Marshal.AddRef(device);
            using var desktop = new ID3D12Device(device);

            _heap = desktop.CreateQueryHeap<ID3D12QueryHeap>(new QueryHeapDescription(QueryHeapType.Timestamp, Queries));
            _readback = desktop.CreateCommittedResource(new HeapProperties(HeapType.Readback), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(Queries * sizeof(ulong)), ResourceStates.CopyDest);
            void* data;
            _readback.Map(0, null, &data).CheckError();

            _values = (ulong*)data;
        }
    }

    /// <summary>Drops the heap and every list's pending timestamps (another device, or the end).</summary>
    public static void Detach()
    {
        lock (Gate)
        {
            _heap?.Dispose();
            _readback?.Dispose();
            _heap = null;
            _readback = null;
            _values = null;

            Lists.Clear();
            Clocks.Clear();
            Volatile.Write(ref _pending, 0);
        }
    }

    /// <summary>
    /// A timestamp for the cell at <paramref name="address"/> recorded on <paramref name="list"/>: a query ended and
    /// resolved there. False when no heap exists (the caller then writes the CPU clock, as before).
    /// </summary>
    public static bool Record(XboxObject* list, ulong address)
    {
        var heap = _heap;
        var readback = _readback;

        nint inner = list->Inner;

        if (heap is null || readback is null || ((delegate* unmanaged<nint, int>)ComObject.Slot(inner, GetTypeSlot))(inner) == CopyList)
        {
            return false;
        }

        uint index = (uint)(Interlocked.Increment(ref _next) % Queries);
        ((delegate* unmanaged<nint, nint, int, uint, void>)ComObject.Slot(inner, EndQuerySlot))(inner, heap.NativePointer, TimestampQuery, index);
        ((delegate* unmanaged<nint, nint, int, uint, uint, nint, ulong, void>)ComObject.Slot(inner, ResolveQueryDataSlot))(inner, heap.NativePointer, TimestampQuery, index, 1, readback.NativePointer, (ulong)index * sizeof(ulong));

        int recording = ListMemoryWaits.Of(list)->Recording;
        var stamps = Lists.GetOrAdd((nint)list, static _ => new ListStamps());

        lock (stamps)
        {
            if (stamps.Recording != recording)
            {
                stamps.Recording = recording;
                stamps.Entries.Clear();
            }

            stamps.Entries.Add(new Stamp(address, index));
        }

        Volatile.Write(ref _pending, 1);
        Interlocked.Increment(ref _queried);

        return true;
    }

    /// <summary>
    /// <paramref name="list"/> (a wrapper) ran on <paramref name="queue"/> as the submission that ends at
    /// <paramref name="value"/> of its shim fence: the timestamps of its recording are written to their cells once the
    /// fence is there.
    /// </summary>
    [HotPath]
    public static void Submitted(XboxQueueObject* queue, nint list, ulong value)
    {
        if (Volatile.Read(ref _pending) == 0 || !Lists.TryGetValue(list, out var stamps))
        {
            return;
        }

        Land(queue, list, stamps, value);
    }

    private static void Land(XboxQueueObject* queue, nint list, ListStamps stamps, ulong value)
    {
        Stamp[] entries;

        lock (stamps)
        {
            if (stamps.Entries.Count == 0 || stamps.Recording != ListMemoryWaits.Of((XboxObject*)list)->Recording)
            {
                return;
            }

            entries = [.. stamps.Entries];
        }

        var clock = Clock(queue->Header.Inner);
        nint fence = queue->Fence;

        if (fence == 0 || Completed(fence) >= value)
        {
            Write(entries, clock);

            return;
        }

        var done = new ManualResetEvent(false);
        int hr = ((delegate* unmanaged<nint, ulong, nint, int>)ComObject.Slot(fence, SetEventOnCompletionSlot))(fence, value, done.SafeWaitHandle.DangerousGetHandle());

        if (HResult.Failed(hr))
        {
            done.Dispose();
            Write(entries, clock);

            return;
        }

        _ = ThreadPool.RegisterWaitForSingleObject(done, (_, _) => Finish(done, entries, clock), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    private static void Finish(ManualResetEvent done, Stamp[] entries, QueueClock clock)
    {
        try
        {
            Write(entries, clock);
        }
        finally
        {
            done.Dispose();
        }
    }

    /// <summary>Each resolved tick as the console's clock, written at the CPU address of its cell through the kernel: a page unmapped since is skipped instead of faulting.</summary>
    private static void Write(Stamp[] entries, QueueClock clock)
    {
        ulong* values = _values;
        var runtime = ShimContext.ActiveRuntime;

        if (values == null || runtime is null)
        {
            return;
        }

        foreach (var entry in entries)
        {
            ulong console = ToConsole(values[entry.Index], clock.Frequency, clock.Gpu, clock.Cpu, Stopwatch.Frequency);
            nuint written = 0;
            nint cpu = runtime.XMemPhysical.CpuAddress((nint)entry.Address);

            if (Kernel32.WriteProcessMemory(Kernel32.GetCurrentProcess(), cpu, &console, sizeof(ulong), &written) != 0 && written == sizeof(ulong))
            {
                Interlocked.Increment(ref _landed);
            }
            else
            {
                Interlocked.Increment(ref _unreadable);
            }
        }
    }

    /// <summary>
    /// A desktop GPU tick as the console's 100 MHz clock: first onto the CPU's performance counter through the queue's
    /// calibration (<paramref name="gpu"/> and <paramref name="cpu"/> read at the same moment), then to 100 MHz, the
    /// same line a CPU clock value recorded before took. Without a frequency the tick is passed as it is.
    /// </summary>
    internal static ulong ToConsole(ulong tick, ulong frequency, ulong gpu, long cpu, long cpuFrequency)
    {
        if (frequency == 0 || cpuFrequency == 0)
        {
            return tick;
        }

        double sinceCalibration = (double)((long)tick - (long)gpu) / frequency;
        double seconds = ((double)cpu / cpuFrequency) + sinceCalibration;

        if (seconds < 0)
        {
            return 0;
        }

        return (ulong)Math.Round(seconds * ConsoleTicksPerSecond);
    }

    /// <summary>The queue's timestamp frequency and clock calibration, taken again once older than <see cref="CalibrationMilliseconds"/>.</summary>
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

    private static ulong Completed(nint fence)
    {
        return ((delegate* unmanaged<nint, ulong>)ComObject.Slot(fence, GetCompletedValueSlot))(fence);
    }

    /// <summary>A cell and the query whose result goes there.</summary>
    private readonly record struct Stamp(ulong Address, uint Index);

    /// <summary>A queue's timestamp frequency and a GPU tick with the performance counter read at the same moment.</summary>
    private readonly record struct QueueClock(ulong Frequency, ulong Gpu, long Cpu, long Taken);

    /// <summary>The timestamps of one list's current recording.</summary>
    private sealed class ListStamps
    {
        public int Recording { get; set; }

        public List<Stamp> Entries { get; } = [];
    }
}
