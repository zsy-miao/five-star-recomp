// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using FiveStar.Loader.Shims.D3D12X.Binding;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// <c>--snapshot-self-check &lt;N&gt;[,&lt;pipeline text&gt;...]</c>: the loader's own copies of title data, compared on the CPU
/// with what title memory holds, for one draw, dispatch or ExecuteIndirect in N and every one whose pipeline name holds
/// one of the texts. At the work: the descriptor records the window mirrors for each bound table (as far as the
/// programs read, and apart from that out to 1,024 records and from each root constant that holds a record's offset),
/// the user-data block against the list's registers, and whether root addresses and the bases of buffer view records
/// (those that name a desktop descriptor too: the game keeps plain data in its tables as well) have a page in the
/// address map. At the recording's submission the same again (other threads have filled their tables by then,
/// so a record still differing is one the GPU reads stale), the user-data block against what was uploaded, how far the
/// ring moved since the recording's first block, whether the recording ran before, and where addresses and indirect
/// arguments resolve now. Records the argument clamp ran empty are counted on the GPU (<see cref="IndirectRefusals"/>).
/// </summary>
internal static unsafe class SnapshotSelfCheck
{
    /// <summary>Samples one recording keeps for its submission; later ones are only checked at the work.</summary>
    private const int MaxSamples = 16384;

    /// <summary>Buffer records of a table whose bases are looked up in the address map, and root constants followed, per work.</summary>
    private const uint AddressRecords = 32;
    private const int MaxConstants = 4;

    private const int HighShift = 32;
    private const int Dword1Shift = 32;
    private const int Dword2Shift = 64;
    private const int Dword3Shift = 96;
    private const uint MergedSgprs = 8;
    private const uint PointerRecords = 256;
    private const int DwordsPerRecord = 4;
    private const int DwordBits = 32;
    private const int DesktopIndexDword = 4;
    private const int GenerationDword = 5;

    /// <summary>The record number of an address that is a root parameter's own, not a table record's base.</summary>
    private const uint RootAddress = uint.MaxValue;

    /// <summary>The ring distance reported: half its blocks.</summary>
    private const long FarBlocks = UserDataRing.Blocks / 2;

    private static readonly ConcurrentDictionary<nint, List<SnapshotSample>> Samples = new();
    private static readonly ConcurrentDictionary<nint, bool> Named = new();
    private static IReadOnlyList<string> _texts = [];
    private static long _every = 1;
    private static long _operations;
    private static long _sampled;

    [ThreadStatic]
    private static bool t_sampled;

    [ThreadStatic]
    private static bool t_named;

    /// <summary>Whether the check is on.</summary>
    public static bool Enabled { get; private set; }

    /// <summary>"; [self-check] ..." for the sample line; empty when off.</summary>
    public static string Summary
    {
        get
        {
            if (!Enabled)
            {
                return string.Empty;
            }

            IndirectRefusals.Drain();

            return SnapshotFindings.Summary(Interlocked.Read(ref _operations), Interlocked.Read(ref _sampled));
        }
    }

    /// <summary><c>N[,text...]</c>: one work in N and the pipelines whose name holds a text; null for anything else.</summary>
    public static (int Every, IReadOnlyList<string> Texts)? Parse(string text)
    {
        string[] parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int every) || every < 1)
        {
            return null;
        }

        return (every, parts[1..]);
    }

    /// <summary>Turns the check on with <paramref name="settings"/> (one work in N, and the pipelines its texts name); off for null.</summary>
    public static void Configure((int Every, IReadOnlyList<string> Texts)? settings)
    {
        Enabled = settings is not null;
        _every = settings?.Every ?? 1;
        _texts = settings?.Texts ?? [];
        IndirectRefusals.Enabled = Enabled;

        Named.Clear();
        Samples.Clear();
    }

    /// <summary>A new recording of <paramref name="self"/>: its samples go.</summary>
    public static void Reset(XboxObject* self)
    {
        *ListSelfCheck.Of(self) = default;

        if (Samples.TryGetValue((nint)self, out var samples))
        {
            lock (samples)
            {
                samples.Clear();
            }
        }
    }

    /// <summary>The user data of a bind point of <paramref name="self"/> went into the ring block at <paramref name="address"/>.</summary>
    public static void Uploaded(XboxObject* self, bool compute, ulong address, UserDataRing ring)
    {
        var check = ListSelfCheck.Of(self);

        if (compute)
        {
            check->ComputeBlock = address;
        }
        else
        {
            check->GraphicsBlock = address;
        }

        if (check->FirstSequence == 0)
        {
            check->FirstSequence = ring.Sequence;
        }
    }

    /// <summary>Before a draw, dispatch or ExecuteIndirect of <paramref name="self"/>, its user data flushed: the checks at the work.</summary>
    public static void Work(XboxObject* self, bool compute)
    {
        t_sampled = false;
        nint pipeline = RectangleListState.Of(self)->Pipeline;
        long operation = Interlocked.Increment(ref _operations);
        var bindings = CommandListBindings.Of(self);
        RootLayout* layout = compute ? bindings->ComputeLayout : bindings->GraphicsLayout;
        var views = ShimContext.Runtime.D3D12X.DescriptorHeaps.Views;

        if (layout == null || views is null || (operation % _every != 0 && !IsNamed(pipeline)))
        {
            return;
        }

        t_sampled = true;
        t_named = IsNamed(pipeline);
        Interlocked.Increment(ref _sampled);
        var activity = ListActivity.Of(self);
        var place = new SnapshotPlace((nint)self, pipeline, ShimContext.Runtime.D3D12X.Presenter.Presents, activity->Draws + activity->Dispatches + activity->Indirect);

        uint* data = compute ? bindings->Compute : bindings->Graphics;
        uint first = compute ? UserData.ComputeBase : UserData.GraphicsBase;
        int constants = 0;

        for (uint parameter = 0; parameter < (uint)layout->Count; parameter++)
        {
            uint sgpr = first + layout->Offsets[parameter];

            if (sgpr + layout->Sizes[parameter] <= CommandListBindings.UserDataDwords)
            {
                Parameter(views, place, layout, parameter, data, sgpr, compute, ref constants);
            }
        }

        UserDataBlock(self, place, compute, data, UserData.Used(bindings, compute));
    }

    /// <summary>
    /// The ExecuteIndirect just checked (<see cref="Work"/>) reads its arguments at console address <paramref name="at"/>
    /// from desktop <paramref name="buffer"/> at <paramref name="offset"/>: kept for the submission.
    /// </summary>
    public static void Arguments(XboxObject* self, ulong at, nint buffer, ulong offset)
    {
        if (t_sampled && at != 0)
        {
            var activity = ListActivity.Of(self);
            var place = new SnapshotPlace((nint)self, RectangleListState.Of(self)->Pipeline, ShimContext.Runtime.D3D12X.Presenter.Presents, activity->Draws + activity->Dispatches + activity->Indirect);
            Keep(new SnapshotSample(SnapshotCopy.ArgumentsMoved, place, at, 0, buffer, offset, null));
        }
    }

    /// <summary><paramref name="list"/> (a wrapper) is about to be submitted to <paramref name="queue"/>: the checks at the submission.</summary>
    public static void Submitted(nint list, XboxQueueObject* queue)
    {
        var self = (XboxObject*)list;
        var check = ListSelfCheck.Of(self);
        var d3d12x = ShimContext.Runtime.D3D12X;
        var place = new SnapshotPlace(list, ListActivity.Of(self)->Pipeline, d3d12x.Presenter.Presents, 0);
        var ring = d3d12x.Bindings.Ring;

        if (check->Runs++ != 0)
        {
            SnapshotFindings.Add(SnapshotCopy.RecordingRunAgain, place, 1);
        }

        if (ring is not null && check->FirstSequence != 0 && ring.Sequence - check->FirstSequence > FarBlocks)
        {
            SnapshotFindings.Add(SnapshotCopy.RingDistance, place, 1);
            SnapshotFindings.Log(SnapshotCopy.RingDistance, place, queue->Number, $"{ring.Sequence - check->FirstSequence} blocks since the recording's first of a ring of {UserDataRing.Blocks}, run {check->Runs}");
        }

        if (Samples.TryGetValue(list, out var samples))
        {
            lock (samples)
            {
                foreach (var sample in samples)
                {
                    Again(sample, queue->Number);
                }
            }
        }

        IndirectRefusals.Drain();
        SnapshotFindings.Report(place.Present);
    }

    /// <summary>One root parameter at the work: a table's records, the records at a constant's offset, or a root address.</summary>
    private static void Parameter(ShaderVisibleHeap views, SnapshotPlace place, RootLayout* layout, uint parameter, uint* data, uint sgpr, bool compute, ref int constants)
    {
        var kind = (RootParameterKind)layout->Kinds[parameter];

        if (kind == RootParameterKind.Table)
        {
            Table(views, place, parameter, data[sgpr], Reach(place.Pipeline, sgpr, compute, layout->Extents[parameter]));

            return;
        }

        if (kind != RootParameterKind.Constants)
        {
            Address(place, data[sgpr] | ((ulong)data[sgpr + 1] << HighShift), parameter, RootAddress);

            return;
        }

        for (uint dword = 0; dword < layout->Sizes[parameter] && constants < MaxConstants; dword++)
        {
            uint value = data[sgpr + dword];

            if (value < DescriptorWindow.NullTableBase && value % DescriptorWindow.ViewRecordBytes == 0 && value / DescriptorWindow.ViewRecordBytes < views.Count)
            {
                constants++;
                Records(views, place, SnapshotCopy.RecordsAtConstant, value / DescriptorWindow.ViewRecordBytes, DescriptorWindow.MaxTableRecords);
            }
        }
    }

    /// <summary>The records the programs read through a table pointer, the bases of its first buffer records, and the records past the reach.</summary>
    private static void Table(ShaderVisibleHeap views, SnapshotPlace place, uint parameter, uint pointer, uint reach)
    {
        if (pointer >= DescriptorWindow.NullTableBase || pointer % DescriptorWindow.ViewRecordBytes != 0)
        {
            return;
        }

        uint index = (pointer - DescriptorWindow.ViewBase) / DescriptorWindow.ViewRecordBytes;
        Records(views, place, SnapshotCopy.TableRecords, index, reach);
        Records(views, place, SnapshotCopy.RecordsPastReach, index + reach, DescriptorWindow.MaxTableRecords - reach);

        if (t_named)
        {
            Recycled(views, place, SnapshotCopy.RingSlotRecycled, index, Math.Min(reach, PointerRecords), ListMemoryWaits.Of((XboxObject*)place.List)->Queue);
            Pointers(views, place, index, Math.Min(reach, PointerRecords));
        }

        for (uint i = 0; i < Math.Min(reach, AddressRecords) && index + i < views.Count; i++)
        {
            if (views.TryViewBase(index + i, out ulong address))
            {
                Address(place, address, parameter, i);
            }
        }
    }

    /// <summary>
    /// For a named pipeline: the records at the heap offsets its table's plain data holds. A program loads a descriptor
    /// at an offset it read from a table (PS_DeferredPedTexturedNC_Packed: its textures, at offsets in records 86 and 89
    /// of table 0 from the heap's start), and no bind or reach mirrors such a record.
    /// </summary>
    private static void Pointers(ShaderVisibleHeap views, SnapshotPlace place, uint index, uint records)
    {
        for (uint i = 0; i < records && index + i < views.Count; i++)
        {
            if (!views.TryTitleDwords(index + i, out var dwords) || views.IsBasedView(index + i))
            {
                continue;
            }

            for (int dword = 0; dword < DwordsPerRecord; dword++)
            {
                uint value = (uint)(dwords >> (dword * DwordBits));

                if (value != 0 && value % DescriptorWindow.ViewRecordBytes == 0 && value / DescriptorWindow.ViewRecordBytes < views.Count)
                {
                    Records(views, place, SnapshotCopy.RecordsAtTablePointers, value / DescriptorWindow.ViewRecordBytes, 1);
                    Recycled(views, place, SnapshotCopy.RingSlotRecycled, value / DescriptorWindow.ViewRecordBytes, 1, ListMemoryWaits.Of((XboxObject*)place.List)->Queue);
                }
            }
        }
    }

    /// <summary>
    /// The records among <paramref name="count"/> from <paramref name="index"/> that name a ring descriptor of another
    /// generation than they carry (<see cref="ShaderVisibleHeap.Recycled"/>); at the draw they are kept for the submission.
    /// </summary>
    private static void Recycled(ShaderVisibleHeap views, SnapshotPlace place, SnapshotCopy copy, uint index, uint count, int queue)
    {
        var ring = ShimContext.Runtime.D3D12X.DescriptorHeaps.ViewRing;
        uint recycled = 0;
        uint first = 0;

        if (ring is null)
        {
            return;
        }

        if (copy == SnapshotCopy.RingSlotRecycled)
        {
            Keep(new SnapshotSample(copy, place, index, count, 0, 0, null));
        }

        for (uint i = index; i < index + count && i < views.Count; i++)
        {
            if (views.Recycled(i, ring))
            {
                first = recycled == 0 ? i : first;
                recycled++;
            }
        }

        if (recycled == 0)
        {
            return;
        }

        SnapshotFindings.Add(copy, place, recycled);

        if (SnapshotFindings.Detailed(copy) && views.TryTitleDwords(first, out var dwords))
        {
            SnapshotFindings.Log(copy, place, queue, $"{recycled} of {count} records from heap index {index}; the first is record {first - index}: {Dwords(dwords)}, desktop dword {views.RecordDword(first, DesktopIndexDword)}, generation {views.RecordDword(first, GenerationDword)}");
        }
    }

    /// <summary>Records a table's programs read: the most any of them reaches through that SGPR (a mesh program reads eight lower), else the root signature's extent.</summary>
    private static uint Reach(nint pipeline, uint sgpr, bool compute, uint extent)
    {
        uint reach = extent;

        foreach (var entry in TableReaches.AllOf(pipeline))
        {
            if (entry.Sgpr == sgpr || (!compute && entry.Sgpr + MergedSgprs == sgpr))
            {
                reach = Math.Max(reach, entry.Records);
            }
        }

        return Math.Clamp(reach, 1, DescriptorWindow.MaxTableRecords);
    }

    /// <summary><paramref name="count"/> records from <paramref name="index"/> against the window's mirror, and kept for the submission.</summary>
    private static void Records(ShaderVisibleHeap views, SnapshotPlace place, SnapshotCopy copy, uint index, uint count)
    {
        if (count == 0 || index >= views.Count)
        {
            return;
        }

        Keep(new SnapshotSample(copy, place, index, count, 0, 0, null));
        Compare(views, place, copy, index, count, ListMemoryWaits.Of((XboxObject*)place.List)->Queue);
    }

    private static void Compare(ShaderVisibleHeap views, SnapshotPlace place, SnapshotCopy copy, uint index, uint count, int queue)
    {
        uint stale = views.Stale(index, count, out uint first);

        if (stale == 0)
        {
            return;
        }

        SnapshotFindings.Add(copy, place, stale);

        if (SnapshotFindings.Detailed(copy))
        {
            SnapshotFindings.Log(copy, place, queue, $"{stale} of {count} records from heap index {index}; the first is record {first - index}: title memory {TitleText(views, first)}, mirrored {Dwords(views.MirroredDwords(first))}");
        }
    }

    /// <summary>
    /// A console address the programs read through the map (root parameter <paramref name="parameter"/>, or the base of
    /// <paramref name="record"/> of its table): without a page now it reads zeros; kept for the submission.
    /// </summary>
    private static void Address(SnapshotPlace place, ulong address, uint parameter, uint record)
    {
        if (address == 0)
        {
            return;
        }

        bool mapped = ShimContext.Runtime.D3D12X.MemoryViews.Locate(address, out nint buffer, out ulong offset);
        Keep(new SnapshotSample(SnapshotCopy.AddressMoved, place, address, record, buffer, offset, null));

        if (!mapped)
        {
            string what = record == RootAddress ? $"root parameter {parameter}" : $"the base of record {record} of the table at parameter {parameter}";
            SnapshotFindings.Add(SnapshotCopy.AddressUnmapped, place, 1);
            SnapshotFindings.Log(SnapshotCopy.AddressUnmapped, place, ListMemoryWaits.Of((XboxObject*)place.List)->Queue, $"0x{address:x}, {what}");
        }
    }

    /// <summary>The block the bind point reads against the registers it was uploaded from; the registers are kept for the submission.</summary>
    private static void UserDataBlock(XboxObject* self, SnapshotPlace place, bool compute, uint* data, uint used)
    {
        var check = ListSelfCheck.Of(self);
        var ring = ShimContext.Runtime.D3D12X.Bindings.Ring;
        ulong block = compute ? check->ComputeBlock : check->GraphicsBlock;

        if (block == 0 || ring is null)
        {
            return;
        }

        uint[] uploaded = new ReadOnlySpan<uint>(data, (int)used).ToArray();
        Keep(new SnapshotSample(SnapshotCopy.UserDataAtSubmission, place, block, used, 0, 0, uploaded));

        if (!ring.Holds(block, uploaded))
        {
            SnapshotFindings.Add(SnapshotCopy.UserDataAtDraw, place, 1);
            SnapshotFindings.Log(SnapshotCopy.UserDataAtDraw, place, ListMemoryWaits.Of(self)->Queue, $"block 0x{block:x}, {used} dwords");
        }
    }

    /// <summary>One sample at its recording's submission to queue <paramref name="queue"/>.</summary>
    private static void Again(SnapshotSample sample, int queue)
    {
        var d3d12x = ShimContext.Runtime.D3D12X;

        switch (sample.Copy)
        {
            case SnapshotCopy.TableRecords or SnapshotCopy.RecordsPastReach or SnapshotCopy.RecordsAtConstant or SnapshotCopy.RecordsAtTablePointers:
                var views = d3d12x.DescriptorHeaps.Views;

                if (views is not null)
                {
                    Compare(views, sample.Place, AtSubmission(sample.Copy), (uint)sample.First, sample.Count, queue);
                }

                break;
            case SnapshotCopy.RingSlotRecycled:
                var heap = d3d12x.DescriptorHeaps.Views;

                if (heap is not null)
                {
                    Recycled(heap, sample.Place, SnapshotCopy.RingSlotRecycledAtSubmission, (uint)sample.First, sample.Count, queue);
                }

                break;
            case SnapshotCopy.UserDataAtSubmission:
                var ring = d3d12x.Bindings.Ring;

                if (ring is not null && !ring.Holds(sample.First, sample.Data))
                {
                    SnapshotFindings.Add(sample.Copy, sample.Place, 1);
                    SnapshotFindings.Log(sample.Copy, sample.Place, queue, $"block 0x{sample.First:x}, {sample.Count} dwords; the ring is at block {ring.Sequence}");
                }

                break;
            case SnapshotCopy.AddressMoved:
                AddressAgain(sample, queue);
                break;
            default:
                ArgumentsAgain(sample, queue);
                break;
        }
    }

    private static void AddressAgain(SnapshotSample sample, int queue)
    {
        bool mapped = ShimContext.Runtime.D3D12X.MemoryViews.Locate(sample.First, out nint buffer, out ulong offset);

        if (!mapped)
        {
            SnapshotFindings.Add(SnapshotCopy.AddressUnmappedAtSubmission, sample.Place, 1);
            SnapshotFindings.Log(SnapshotCopy.AddressUnmappedAtSubmission, sample.Place, queue, $"0x{sample.First:x} (buffer 0x{sample.Buffer:x} at the draw)");
        }
        else if (sample.Buffer != 0 && (buffer != sample.Buffer || offset != sample.Offset))
        {
            SnapshotFindings.Add(SnapshotCopy.AddressMoved, sample.Place, 1);
            SnapshotFindings.Log(SnapshotCopy.AddressMoved, sample.Place, queue, $"0x{sample.First:x}: buffer 0x{sample.Buffer:x} + 0x{sample.Offset:x} at the draw, 0x{buffer:x} + 0x{offset:x} now");
        }
    }

    private static void ArgumentsAgain(SnapshotSample sample, int queue)
    {
        if (!ShimContext.Runtime.D3D12X.GameMemory.TryFind(sample.First, out var range) || range.Resource == 0)
        {
            return;
        }

        ulong offset = sample.First - range.GameAddress;

        if (range.Resource != sample.Buffer || offset != sample.Offset)
        {
            SnapshotFindings.Add(SnapshotCopy.ArgumentsMoved, sample.Place, 1);
            SnapshotFindings.Log(SnapshotCopy.ArgumentsMoved, sample.Place, queue, $"0x{sample.First:x}: buffer 0x{sample.Buffer:x} + 0x{sample.Offset:x} at the ExecuteIndirect, 0x{range.Resource:x} + 0x{offset:x} now");
        }
    }

    private static SnapshotCopy AtSubmission(SnapshotCopy copy)
    {
        return copy switch
        {
            SnapshotCopy.TableRecords => SnapshotCopy.TableRecordsAtSubmission,
            SnapshotCopy.RecordsPastReach => SnapshotCopy.RecordsPastReachAtSubmission,
            SnapshotCopy.RecordsAtTablePointers => SnapshotCopy.RecordsAtTablePointersAtSubmission,
            _ => SnapshotCopy.RecordsAtConstantAtSubmission,
        };
    }

    private static void Keep(SnapshotSample sample)
    {
        var samples = Samples.GetOrAdd(sample.Place.List, static _ => []);

        lock (samples)
        {
            if (samples.Count < MaxSamples)
            {
                samples.Add(sample);
            }
        }
    }

    private static bool IsNamed(nint pipeline)
    {
        if (_texts.Count == 0 || pipeline == 0)
        {
            return false;
        }

        return Named.GetOrAdd(pipeline, static key =>
        {
            string name = QueueProgress.PipelineName(key);

            return _texts.Any(text => name.Contains(text, StringComparison.OrdinalIgnoreCase));
        });
    }

    /// <summary>The record's title memory dwords, or "unreadable" when its page cannot be read now.</summary>
    private static string TitleText(ShaderVisibleHeap views, uint index)
    {
        if (!views.TryTitleDwords(index, out var dwords))
        {
            return "unreadable";
        }

        return Dwords(dwords);
    }

    /// <summary>The four dwords of a record, lowest first.</summary>
    private static string Dwords(UInt128 record)
    {
        if (record == UInt128.MaxValue)
        {
            return "never";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{(uint)record:x8} {(uint)(record >> Dword1Shift):x8} {(uint)(record >> Dword2Shift):x8} {(uint)(record >> Dword3Shift):x8}");
    }
}
