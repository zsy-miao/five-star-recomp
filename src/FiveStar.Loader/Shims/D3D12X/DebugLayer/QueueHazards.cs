// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// With the debug layer on: its error #1047 (a buffer still referenced by writes in flight on another queue when a
/// submission that writes it starts) joined with what the shim knows about that submission. Each message names the
/// buffer and the two queues; here the buffer becomes the range of title memory it covers, the queues their numbers,
/// and the submission its list's pipeline and whether a memory wait of that list is on a cell written from the other
/// queue (<see cref="MemoryWaits"/>). A pair with no such wait is either two regions of one large buffer or an order
/// the game expects and nothing here keeps. The buffers cover large ranges, so a line is a lead, not a finding.
/// </summary>
internal static class QueueHazards
{
    /// <summary>D3D12_MESSAGE_ID_RESOURCE_BARRIER_... 1047 (d3d12sdklayers.h): simultaneous access from two queues.</summary>
    public const int MessageId = 1047;

    private const int Shown = 40;
    private const long ReportEvery = 2000;
    private const int NoQueue = -1;
    private const int MaxQueueBit = 31;
    private const int HexBase = 16;
    private const int ResourceGroup = 1;
    private const int QueueGroup = 2;

    /// <summary>ID3D12Resource::GetDesc, GetGPUVirtualAddress and GetHeapProperties; D3D12_HEAP_PROPERTIES in ints (d3d12.h).</summary>
    private const int GetDescSlot = 10;
    private const int GetGpuVirtualAddressSlot = 11;
    private const int GetHeapPropertiesSlot = 14;
    private const int HeapPropertiesInts = 5;

    private static readonly Regex Pattern = new(@"Resource \(0x([0-9A-Fa-f]+):.*?another Command Queue \(0x([0-9A-Fa-f]+):", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<nint, AddressRange> Ranges = new();
    private static readonly ConcurrentDictionary<Hazard, long> Rows = new();
    private static readonly ConcurrentDictionary<nint, string> Described = new();

    private static long _messages;

    [ThreadStatic]
    private static int _queue;

    [ThreadStatic]
    private static nint _pipeline;

    [ThreadStatic]
    private static int _waits;

    [ThreadStatic]
    private static uint _writerQueues;

    /// <summary>Set once the debug layer delivers its messages (<see cref="InfoQueueLog"/>); off, nothing here costs anything.</summary>
    public static bool Enabled { get; set; }

    /// <summary>A desktop buffer was placed over title memory (<see cref="AddressTable"/>).</summary>
    public static void Placed(AddressRange range, LoaderLog log)
    {
        if (!Enabled || range.Resource == 0)
        {
            return;
        }

        Ranges[range.Resource] = range;
        log.Info($"  [buffer range] desktop buffer 0x{range.Resource:x} covers title memory 0x{range.GameAddress:x} to 0x{range.GameAddress + range.Size:x} (0x{range.Size:x} bytes)");
    }

    /// <summary>
    /// The calling thread gives <paramref name="queue"/> a list cut at its waits, or a run of lists without waits;
    /// <paramref name="pipeline"/> is the last pipeline of that list, or of the run's first list (0 for none).
    /// </summary>
    public static void List(int queue, nint pipeline)
    {
        _queue = queue;
        _pipeline = pipeline;
        _waits = 0;
        _writerQueues = 0;
    }

    /// <summary>The list being submitted holds a wait on a cell a list on <paramref name="writerQueue"/> writes (negative: no writer list is submitted yet).</summary>
    public static void Waited(int writerQueue)
    {
        _waits++;

        if (writerQueue is >= 0 and <= MaxQueueBit)
        {
            _writerQueues |= 1u << writerQueue;
        }
    }

    /// <summary>
    /// A #1047 message, delivered on the thread whose ExecuteCommandLists caused it; true every
    /// <see cref="ReportEvery"/> messages, when <see cref="Lines"/> are due in the log (a run that crashes logs no end).
    /// </summary>
    public static bool Message(string description)
    {
        var match = Pattern.Match(description);

        if (!match.Success)
        {
            return false;
        }

        nint resource = Pointer(match.Groups[ResourceGroup].Value);

        // The resource is in use by the submission being made, so it is alive to describe (with the debug layer's
        // callback on; a message given here otherwise names no real resource).
        if (Enabled && !Ranges.ContainsKey(resource))
        {
            Described.GetOrAdd(resource, Describe);
        }

        int inFlight = MemoryWaits.QueueNumber(Pointer(match.Groups[QueueGroup].Value));
        var order = WaitOrder.None;

        if (inFlight != NoQueue && inFlight <= MaxQueueBit && (_writerQueues & (1u << inFlight)) != 0)
        {
            order = WaitOrder.OnThatQueue;
        }
        else if (_waits != 0)
        {
            order = WaitOrder.OnOtherCells;
        }

        Rows.AddOrUpdate(new Hazard(resource, inFlight, _queue, _pipeline, order), 1, static (_, count) => count + 1);

        return Interlocked.Increment(ref _messages) % ReportEvery == 0;
    }

    /// <summary>The <see cref="Shown"/> most frequent hazards, one a line, after a line of totals; empty when none was seen.</summary>
    public static string[] Lines()
    {
        var rows = Rows.ToArray();

        if (rows.Length == 0)
        {
            return [];
        }

        long ordered = rows.Where(row => row.Key.Order == WaitOrder.OnThatQueue).Sum(row => row.Value);
        long other = rows.Where(row => row.Key.Order == WaitOrder.OnOtherCells).Sum(row => row.Value);
        long none = rows.Where(row => row.Key.Order == WaitOrder.None).Sum(row => row.Value);
        var lines = new List<string> { string.Create(CultureInfo.InvariantCulture, $"{rows.Length} kinds over {Ranges.Count} placed buffers: {ordered} with a wait on a cell written from the queue in flight, {other} with waits on other cells only, {none} with no wait") };
        lines.AddRange(rows.OrderByDescending(row => row.Value).Take(Shown).Select(row => Line(row.Key, row.Value)));

        return [.. lines];
    }

    private static string Line(Hazard hazard, long count)
    {
        string buffer = string.Create(CultureInfo.InvariantCulture, $"buffer 0x{hazard.Resource:x} (not over title memory; {Described.GetValueOrDefault(hazard.Resource, "not described")})");

        if (Ranges.TryGetValue(hazard.Resource, out var range))
        {
            buffer = string.Create(CultureInfo.InvariantCulture, $"title memory 0x{range.GameAddress:x} to 0x{range.GameAddress + range.Size:x}");
        }

        string by = "lists with no pipeline";

        if (hazard.Pipeline != 0)
        {
            by = QueueProgress.PipelineName(hazard.Pipeline);
        }

        return string.Create(CultureInfo.InvariantCulture, $"x{count} {buffer}: writes in flight on queue #{hazard.InFlight}, started on queue #{hazard.Queue} by {by}: {hazard.Order}");
    }

    /// <summary>
    /// A buffer not over title memory as the runtime describes it: its size, flags, heap type and GPU address, to tell
    /// which of the loader's own buffers it is (their sizes are their constants).
    /// </summary>
    private static unsafe string Describe(nint resource)
    {
        ResourceDescription description;
        ((delegate* unmanaged<nint, ResourceDescription*, ResourceDescription*>)ComObject.Slot(resource, GetDescSlot))(resource, &description);
        ulong address = ((delegate* unmanaged<nint, ulong>)ComObject.Slot(resource, GetGpuVirtualAddressSlot))(resource);

        int* heap = stackalloc int[HeapPropertiesInts];
        int heapFlags = 0;
        int hr = ((delegate* unmanaged<nint, int*, int*, int>)ComObject.Slot(resource, GetHeapPropertiesSlot))(resource, heap, &heapFlags);
        string type = "a reserved resource";

        if (hr >= 0)
        {
            type = string.Create(CultureInfo.InvariantCulture, $"heap type {heap[0]}, heap flags 0x{heapFlags:x}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"0x{description.Width:x} bytes, flags 0x{description.Flags:x}, {type}, GPU 0x{address:x}");
    }

    private static nint Pointer(string hex)
    {
        return (nint)Convert.ToUInt64(hex, HexBase);
    }

    /// <summary>Whether the list that started the work holds a memory wait that orders it after the other queue.</summary>
    private enum WaitOrder
    {
        /// <summary>The list holds no memory wait.</summary>
        None,

        /// <summary>The list holds waits, none on a cell a list on the other queue writes.</summary>
        OnOtherCells,

        /// <summary>The list holds a wait on a cell written from the queue whose work is in flight.</summary>
        OnThatQueue,
    }

    /// <summary>One row's key.</summary>
    private readonly record struct Hazard(nint Resource, int InFlight, int Queue, nint Pipeline, WaitOrder Order);
}
