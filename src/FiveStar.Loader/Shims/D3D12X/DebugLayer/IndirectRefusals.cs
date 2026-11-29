// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Loader.Shims.D3D12X.Present;
using FiveStar.Loader.Shims.D3D12X.States;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// With <c>--snapshot-self-check</c>: the indirect records the argument clamp ran empty (<see cref="IndirectClamp"/>,
/// <see cref="IndirectBatch"/>, <see cref="IndirectGather"/>), which only the GPU knows. The clamp programs count them in
/// the 256 bytes that hold a recording's budget counter: dword 1 the records refused by the work budget, dword 2 those
/// emptied for their size, dword 3 the entries written, then up to 30 entries of a pipeline's tag (bit 31: a size cap)
/// and the size asked. A recording copies that area into a readback slot when it closes (a gather prelude after its
/// passes); a slot is read once it has settled, and each refusal goes to <see cref="SnapshotFindings"/>.
/// </summary>
internal static unsafe class IndirectRefusals
{
    /// <summary>Bytes of the area in front of a scratch piece or a gather buffer's records.</summary>
    public const uint AreaBytes = 256;

    private const int Slots = 2048;
    private const int CopyBufferRegionSlot = 15;
    private const int MapSlot = 8;

    /// <summary>D3D12_HEAP_TYPE_READBACK and D3D12_RESOURCE_STATE_COPY_DEST.</summary>
    private const int ReadbackHeap = 3;
    private const int CopyDestState = 0x400;

    /// <summary>How long after its recording a copy is read: the GPU has run it by then.</summary>
    public const long DefaultSettleMilliseconds = 1000;
    private const int BudgetDword = 1;
    private const int CapDword = 2;
    private const int EntriesDword = 3;
    private const int FirstEntryDword = 4;
    private const int EntryDwords = 2;
    private const uint MaxEntries = 30;
    private const uint TagMask = 0x7FFFFFFF;

    private static readonly object Gate = new();
    private static readonly Slot[] Taken = new Slot[Slots];
    private static readonly ConcurrentDictionary<nint, uint> Tags = new();
    private static readonly List<nint> Tagged = [0];
    private static nint _device;
    private static nint _readback;
    private static uint* _values;
    private static long _next;
    private static long _drained;
    private static long _missed;
    private static uint _largest;

    /// <summary>Whether recordings copy their counters (set with the self-check).</summary>
    public static bool Enabled { get; set; }

    /// <summary>A copy recorded this recently may not have run yet (tests set it).</summary>
    public static long SettleMilliseconds { get; set; } = DefaultSettleMilliseconds;

    /// <summary>"; clamp counters of N recordings read ..." for the sample line.</summary>
    public static string Summary
    {
        get
        {
            lock (Gate)
            {
                return string.Create(CultureInfo.InvariantCulture, $"; clamp counters of {_drained} recordings and preludes read, the most work charged {_largest} of {IndirectClamp.WorkBudget}, {_missed} not copied (slots full)");
            }
        }
    }

    /// <summary>The tag the clamp programs write for records of <paramref name="pipeline"/>; 0 when off.</summary>
    [HotPath]
    public static uint Tag(nint pipeline)
    {
        if (!Enabled)
        {
            return 0;
        }

        return TagOf(pipeline);
    }

    /// <summary>Before the game's Close of <paramref name="self"/>: its scratch's counters are copied.</summary>
    public static void Closing(XboxObject* self)
    {
        var scratch = ListIndirectScratch.Of(self);

        if (scratch->Buffer != 0 && scratch->Budget != 0)
        {
            IndirectBatch.End(self);
            Scratch(self, scratch->Buffer, scratch->Budget - 1);
        }
    }

    /// <summary>The counters at <paramref name="budget"/> of scratch <paramref name="buffer"/>, which no clamp of the recording uses from here on.</summary>
    public static void Scratch(XboxObject* self, nint buffer, ulong budget)
    {
        nint list = self->Inner;
        ClampBarriers.BeforeCopy(list, buffer);
        Copy(list, buffer, budget, (nint)self, ListMemoryWaits.Of(self)->Queue, false);
        ClampBarriers.AfterCopy(list, buffer);
    }

    /// <summary>In a gather prelude <paramref name="list"/>, after its passes left <paramref name="buffer"/> common: its counters are copied.</summary>
    public static void Gathered(nint list, nint buffer, nint wrapper, int queue)
    {
        BarrierWriter.Transition(list, buffer, ResourceStates.Common, TransitionBarrier.CopySourceState);
        Copy(list, buffer, 0, wrapper, queue, true);
        BarrierWriter.Transition(list, buffer, TransitionBarrier.CopySourceState, ResourceStates.Common);
    }

    /// <summary>Reads every settled slot: its refusals are counted and the first logged.</summary>
    public static void Drain()
    {
        lock (Gate)
        {
            long now = Environment.TickCount64;

            while (_drained < _next && now - Taken[_drained % Slots].At >= SettleMilliseconds)
            {
                Read((int)(_drained % Slots));
                _drained++;
            }
        }
    }

    private static uint TagOf(nint pipeline)
    {
        return Tags.GetOrAdd(pipeline, static key =>
        {
            lock (Tagged)
            {
                Tagged.Add(key);

                return (uint)(Tagged.Count - 1);
            }
        });
    }

    private static nint Pipeline(uint tag)
    {
        lock (Tagged)
        {
            if (tag >= (uint)Tagged.Count)
            {
                return 0;
            }

            return Tagged[(int)tag];
        }
    }

    private static void Copy(nint list, nint buffer, ulong offset, nint wrapper, int queue, bool gathered)
    {
        int slot;

        lock (Gate)
        {
            if (!Ready() || _next - _drained >= Slots)
            {
                _missed++;

                return;
            }

            slot = (int)(_next++ % Slots);
            Taken[slot] = new Slot(wrapper, ShimContext.Runtime.D3D12X.Presenter.Presents, queue, Environment.TickCount64, gathered);
        }

        ((delegate* unmanaged<nint, nint, ulong, nint, ulong, ulong, void>)ComObject.Slot(list, CopyBufferRegionSlot))(list, _readback, (ulong)slot * AreaBytes, buffer, offset, AreaBytes);
    }

    /// <summary>One slot's counters into the findings; the slot is zeroed, so a copy that never runs reads as nothing.</summary>
    private static void Read(int slot)
    {
        var area = new Span<uint>(_values + (slot * (AreaBytes / sizeof(uint))), (int)(AreaBytes / sizeof(uint)));
        var taken = Taken[slot];
        uint named = Math.Min(area[EntriesDword], MaxEntries);
        long unnamed = (long)area[BudgetDword] + area[CapDword] - named;
        _largest = Math.Max(_largest, area[0]);

        for (int entry = 0; entry < named; entry++)
        {
            uint head = area[FirstEntryDword + (entry * EntryDwords)];
            var copy = head > TagMask ? SnapshotCopy.CapEmptied : SnapshotCopy.BudgetRefused;
            var place = new SnapshotPlace(taken.List, Pipeline(head & TagMask), taken.Present, 0);
            SnapshotFindings.Add(copy, place, 1);

            if (SnapshotFindings.Detailed(copy))
            {
                SnapshotFindings.Log(copy, place, taken.Queue, $"a record asking {area[FirstEntryDword + (entry * EntryDwords) + 1]} ({Source(taken.Gathered)}); the recording charged {area[0]} of its budget, {area[BudgetDword]} records refused and {area[CapDword]} emptied for their size");
            }
        }

        if (unnamed > 0)
        {
            SnapshotFindings.Add(SnapshotCopy.BudgetRefused, new SnapshotPlace(taken.List, 0, taken.Present, 0), unnamed);
        }

        area.Clear();
    }

    private static string Source(bool gathered)
    {
        if (gathered)
        {
            return "clamped by a gather prelude";
        }

        return "clamped in the list";
    }

    /// <summary>The readback slots on the current device, made at the first copy; under the lock.</summary>
    private static bool Ready()
    {
        nint device = ShimContext.Runtime.D3D12X.Objects.DesktopDevice;

        if (_values != null && device == _device)
        {
            return true;
        }

        nint buffer = DesktopCalls.CreateBuffer(device, new HeapProperties { Type = ReadbackHeap }, Slots * AreaBytes, 0, CopyDestState);
        void* data = null;

        if (buffer == 0 || HResult.Failed(((delegate* unmanaged<nint, uint, void*, void**, int>)ComObject.Slot(buffer, MapSlot))(buffer, 0, null, &data)))
        {
            return false;
        }

        // A new device (tests make one each): the old slots are left to it, and nothing of them is read.
        (_device, _readback) = (device, buffer);
        _values = (uint*)data;
        (_next, _drained) = (0, 0);
        new Span<uint>(_values, (int)(Slots * AreaBytes / sizeof(uint))).Clear();

        return true;
    }

    /// <summary>A slot's copy: the list (a wrapper) whose counters it holds (its gather prelude's, or its scratch's), the present and queue it was recorded for, and when.</summary>
    private readonly record struct Slot(nint List, long Present, int Queue, long At, bool Gathered);
}
