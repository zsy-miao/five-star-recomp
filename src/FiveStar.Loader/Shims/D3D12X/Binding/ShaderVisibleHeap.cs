// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using FiveStar.Loader.Memory;

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// One of the game's shader-visible heaps, or one of its CPU-only view heaps. Its descriptors live in title memory as
/// on the console, one record per descriptor: a buffer view's V# as the hardware lays it out, its console base address
/// in dword 0 and dword 1 bits 0-15 (<see cref="BufferRecord"/>), else the index in the desktop shader-visible heap
/// standing behind it in dword 0. A record with a base address keeps that desktop index in dword 4 (the shim's copies to
/// desktop heaps read it); the window mirror holds it in dword 4 for every record, for the debug readers. The game copies these
/// records itself (its per-draw tables, 0x144d9efc0, also from CPU-only heaps), so a table in title memory names
/// desktop descriptors wherever the game put it. For a shader-visible heap the <see cref="DescriptorWindow"/> holds a
/// mirror of dwords 0 to 3 of every record, which programs read through a table's pointer; a record is mirrored when
/// the shim writes it and again when a table that covers it is bound. A CPU-only heap takes fresh desktop descriptors
/// from a <see cref="DescriptorRing"/> on every write and is never mirrored.
/// </summary>
internal sealed unsafe class ShaderVisibleHeap
{
    /// <summary>A shadow value no title record has been mirrored from yet.</summary>
    private static readonly UInt128 NotMirrored = UInt128.MaxValue;

    /// <summary>The record dwords holding the buffer fields, in title memory and in the window.</summary>
    private const int StrideDword = 1;
    private const int RecordsDword = 2;
    private const int FormatDword = 3;

    /// <summary>The desktop index of every record, past the V#, in records of 32 bytes (view heaps).</summary>
    private const int DesktopDword = DescriptorWindow.MirroredDesktopDword;

    /// <summary>Dword 5 of a record written into a CPU-only heap: the generation of the ring descriptor it names (<see cref="DescriptorRing"/>).</summary>
    private const int GenerationDword = 5;
    private const uint HighMask = 0xFFFF;

    /// <summary>Dwords of a record the mirror looks at (the V# and the desktop index), and the locks' ranges.</summary>
    private const int CopiedDwords = 8;
    private const int RangeShift = 10;
    private const int Ranges = 64;
    private const int BaseHighShift = 32;

    private readonly byte* _title;
    private readonly nint _desktopStart;
    private readonly DescriptorRemap? _remap;
    private readonly DescriptorRing? _ring;
    private readonly DescriptorWindow _window;
    private readonly HeapRecords _layout;

    /// <summary>The dwords 0 to 3 last mirrored to the window, per record.</summary>
    private readonly UInt128[] _shadow;

    /// <summary>The locks of the mirror, one for each run of 1,024 records (a table's most), shared round.</summary>
    private const int BindsPerCount = 256;

    private static long _compared;
    private static long _changed;

    [ThreadStatic]
    private static long _boundRecords;

    [ThreadStatic]
    private static long _changedAtBinds;

    [ThreadStatic]
    private static int _bindsCounted;

    [ThreadStatic]
    private static bool _inBind;

    private readonly object[] _ranges = [.. Enumerable.Range(0, Ranges).Select(_ => new object())];

    /// <param name="title">The title memory of the heap (its CPU and GPU start for the game).</param>
    /// <param name="count">Descriptors in the game heap.</param>
    /// <param name="increment">Bytes per descriptor, in title memory as on the desktop.</param>
    /// <param name="desktopStart">The desktop CPU handle of desktop index 0.</param>
    /// <param name="layout">Where the records of the heap lie in the window and which desktop indices they may name.</param>
    /// <param name="remap">Game to desktop indices; null when they are equal.</param>
    /// <param name="window">The window the records are mirrored to.</param>
    /// <param name="ring">For a CPU-only heap, where its writes take desktop descriptors; null for a shader-visible heap.</param>
    public ShaderVisibleHeap(nint title, uint count, uint increment, nint desktopStart, HeapRecords layout, DescriptorRemap? remap, DescriptorWindow window, DescriptorRing? ring)
    {
        _ring = ring;
        _title = (byte*)title;
        Count = count;
        Increment = increment;
        _desktopStart = desktopStart;

        _remap = remap;
        _window = window;
        _layout = layout;

        _shadow = new UInt128[count];

        if (ring is null)
        {
            BindPages.Size((ulong)count * increment);
        }

        Array.Fill(_shadow, NotMirrored);
    }

    /// <summary>Records compared at table binds and of them found changed, over every heap (sampled per thread in runs of <see cref="BindsPerCount"/> binds).</summary>
    public static string BindSummary => $"{Interlocked.Read(ref _compared)} records compared at table binds, {Interlocked.Read(ref _changed)} of them found changed{BindPages.Summary}";

    public uint Count { get; }

    public uint Increment { get; }

    public nint Title => (nint)_title;

    /// <summary>Whether programs read the heap through the window (a shader-visible heap).</summary>
    public bool Mirrored => _ring is null;

    /// <summary>The game index of a handle (CPU or GPU, both title memory addresses); false outside the heap.</summary>
    [HotPath]
    public bool TryIndex(ulong handle, out uint index)
    {
        ulong offset = handle - (ulong)_title;
        index = 0;

        if (offset >= (ulong)Count * Increment)
        {
            return false;
        }

        index = (uint)(offset / Increment);

        return true;
    }

    /// <summary>
    /// A new descriptor at <paramref name="index"/> and the <paramref name="count"/> - 1 after it (one desktop run): the
    /// desktop CPU handle to write it to, with its records written (<paramref name="buffer"/>'s fields for a buffer
    /// view, else none); 0 when no desktop descriptor is left for it.
    /// </summary>
    [HotPath]
    public nint Destination(uint index, uint count, BufferRecord buffer)
    {
        uint desktop = _ring is null ? DesktopIndex(index) : _ring.Next(count, this, index);

        if (desktop == DescriptorRemap.Unmapped)
        {
            return 0;
        }

        for (uint i = 0; i < count; i++)
        {
            WriteRecord(index + i, desktop + i, buffer);
        }

        if (Resources.DepthTwins.Any)
        {
            Resources.DepthTwins.Overwritten(desktop, count);
        }

        nint start = _desktopStart + (nint)((ulong)desktop * Increment);

        // The desktop descriptors are about to be rewritten: a stand-in fill must not take one for the UAV it was.
        if (RtStandIns.Enabled)
        {
            UavViews.Forget(start, count, Increment);
        }

        return start;
    }

    /// <summary>The desktop CPU handle of the descriptor the record at <paramref name="index"/> names.</summary>
    [HotPath]
    public nint Source(uint index)
    {
        return _desktopStart + (nint)((ulong)Valid(Desktop(Record(index))) * Increment);
    }

    /// <summary>
    /// Dword <paramref name="dword"/> of the record at <paramref name="index"/> in title memory, for the diagnostics
    /// (<see cref="DebugLayer.ViewLiveness"/>): read through <see cref="GuardedRead"/>, 0 when it cannot be read now.
    /// </summary>
    public uint RecordDword(uint index, int dword)
    {
        uint value = 0;

        if (index >= Count || !GuardedRead.TryCopy((nint)(Record(index) + dword), &value, sizeof(uint)))
        {
            return 0;
        }

        return value;
    }

    /// <summary>
    /// <c>--snapshot-self-check</c>: how many of the <paramref name="count"/> records from <paramref name="index"/> hold
    /// other dwords 0 to 3 in title memory than the window mirrors, and the first of them. A record never mirrored
    /// counts once title memory holds anything; one whose title memory cannot be read now is not counted. Title memory
    /// is read only through <see cref="GuardedRead"/>: a direct read faulted on an unmapped page (issue #64).
    /// </summary>
    public uint Stale(uint index, uint count, out uint first)
    {
        first = 0;
        uint stale = 0;

        if (_ring is not null || index >= Count)
        {
            return 0;
        }

        if (count > Count - index)
        {
            count = Count - index;
        }

        for (uint i = index; i < index + count; i++)
        {
            if (!TryTitleDwords(i, out var title))
            {
                continue;
            }

            var seen = _shadow[i];

            if (title == seen || (seen == NotMirrored && title == UInt128.Zero))
            {
                continue;
            }

            if (stale == 0)
            {
                first = i;
            }

            stale++;
        }

        return stale;
    }

    /// <summary>
    /// <c>--mirror-whole-heap</c>: mirrors the records among the <paramref name="count"/> from <paramref name="index"/>
    /// that title memory holds otherwise than the window, whatever table they belong to, and returns how many. Programs
    /// load descriptors at heap offsets they read from table data (the ped pixel programs their textures), records no
    /// bind and no reach names. Title memory is copied page by page through <see cref="GuardedRead"/> into
    /// <paramref name="scratch"/> (<see cref="ScratchBytes"/>): the heap's memory is not all committed.
    /// </summary>
    public uint MirrorCopied(uint index, uint count, byte* scratch)
    {
        byte* window = _window.Data;
        uint written = 0;

        if (_ring is not null || window == null || index >= Count)
        {
            return 0;
        }

        uint end = index + Math.Min(count, Count - index);
        uint perCopy = ScratchBytes / Increment;

        for (uint first = index; first < end; first += perCopy)
        {
            uint records = Math.Min(perCopy, end - first);

            if (GuardedRead.TryCopy((nint)Record(first), scratch, records * Increment))
            {
                written += MirrorFrom(first, records, scratch, window);
            }
        }

        return written;
    }

    /// <summary>Bytes of title memory <see cref="MirrorCopied"/> copies at a time: a page.</summary>
    public const uint ScratchBytes = 4096;

    private uint MirrorFrom(uint first, uint records, byte* copy, byte* window)
    {
        uint written = 0;

        for (uint i = 0; i < records; i++)
        {
            uint* record = (uint*)(copy + (i * Increment));
            ref UInt128 seen = ref _shadow[first + i];
            var title = *(UInt128*)record;

            if (title != seen && !(seen == NotMirrored && title == UInt128.Zero))
            {
                Write(first + i, record, ref seen, window);
                written++;
            }
        }

        return written;
    }

    /// <summary>Whether the record at <paramref name="index"/> (of a CPU-only heap, committed memory) still names desktop descriptor <paramref name="desktop"/>.</summary>
    [HotPath]
    public bool Names(uint index, uint desktop)
    {
        return index < Count && Desktop(Record(index)) == desktop;
    }

    /// <summary>
    /// <c>--snapshot-self-check</c>: whether the record at <paramref name="index"/> is a copy of a CPU-only heap's record
    /// whose descriptor <paramref name="ring"/> has handed out again since: it names another view now. False for a record
    /// without a generation, one with a console base (not read through its descriptor) and one that cannot be read.
    /// </summary>
    public bool Recycled(uint index, DescriptorRing ring)
    {
        uint* record = stackalloc uint[GenerationDword + 1];

        if (index >= Count || Increment <= GenerationDword * sizeof(uint) || !GuardedRead.TryCopy((nint)Record(index), record, (nuint)((GenerationDword + 1) * sizeof(uint))))
        {
            return false;
        }

        // A record with a console base is read through the address map: the descriptor it once named does not matter
        // (the game keeps such copies in its culling tables across frames, as the V# bytes stay valid on the console).
        if ((record[StrideDword] & HighMask) != 0)
        {
            return false;
        }

        uint current = ring.Generation(Desktop(record));

        return record[GenerationDword] != 0 && current != 0 && current != record[GenerationDword];
    }

    /// <summary>Dwords 0 to 3 of the record at <paramref name="index"/> as the window mirrors them; all ones for one never mirrored.</summary>
    public UInt128 MirroredDwords(uint index)
    {
        return _shadow[index];
    }

    /// <summary>
    /// Whether the record at <paramref name="index"/> is a buffer view's with a console base as the shim writes one: a
    /// base and, in dword 4, a desktop index of the heap. The game also keeps plain data in its tables, which is none.
    /// </summary>
    public bool IsBasedView(uint index)
    {
        return TryViewBase(index, out _);
    }

    /// <summary>Dwords 0 to 3 of the record at <paramref name="index"/> in title memory; false when it cannot be read now.</summary>
    public bool TryTitleDwords(uint index, out UInt128 dwords)
    {
        dwords = UInt128.Zero;
        UInt128 read;

        if (index >= Count || !GuardedRead.TryCopy((nint)Record(index), &read, (nuint)sizeof(UInt128)))
        {
            return false;
        }

        dwords = read;

        return true;
    }

    /// <summary>
    /// <c>--snapshot-self-check</c>: the console base of the record at <paramref name="index"/> when it is a buffer view's
    /// as the shim writes one (<see cref="IsBasedView"/>), read through <see cref="GuardedRead"/>; false for any other
    /// record and for one whose title memory cannot be read now.
    /// </summary>
    public bool TryViewBase(uint index, out ulong address)
    {
        address = 0;
        uint* record = stackalloc uint[DesktopDword + 1];

        if (index >= Count || !HasDesktopDword || !GuardedRead.TryCopy((nint)Record(index), record, (nuint)((DesktopDword + 1) * sizeof(uint))))
        {
            return false;
        }

        uint high = record[StrideDword] & HighMask;

        if (high == 0 || Valid(record[DesktopDword]) != record[DesktopDword])
        {
            return false;
        }

        address = record[0] | ((ulong)high << BaseHighShift);

        return true;
    }

    /// <summary>
    /// Writes <paramref name="buffer"/>'s V# fields into the record at <paramref name="index"/>, keeping the desktop
    /// descriptor it names (a copy from a desktop heap, <see cref="DesktopRecords"/>).
    /// </summary>
    [HotPath]
    public void SetFields(uint index, BufferRecord buffer)
    {
        if (index < Count)
        {
            WriteRecord(index, Desktop(Record(index)), buffer);
        }
    }

    /// <summary>Descriptors from <paramref name="index"/> that one desktop run holds.</summary>
    [HotPath]
    public uint RunLength(uint index)
    {
        if (_remap is null || _ring is not null)
        {
            return Count - index;
        }

        return DescriptorRemap.RunLength(index);
    }

    /// <summary>Copies records inside the heap, as the console copies descriptor bytes.</summary>
    [HotPath]
    public void CopyRecords(uint destination, uint source, uint count)
    {
        Buffer.MemoryCopy(Record(source), Record(destination), (ulong)(Count - destination) * Increment, (ulong)count * Increment);
        Mirror(destination, count);
    }

    /// <summary>Copies records from another title-memory heap of the same kind: both name descriptors of the desktop shader-visible heap.</summary>
    [HotPath]
    public void CopyRecords(uint destination, ShaderVisibleHeap source, uint sourceIndex, uint count)
    {
        Buffer.MemoryCopy(source.Record(sourceIndex), Record(destination), (ulong)(Count - destination) * Increment, (ulong)count * Increment);
        Mirror(destination, count);
    }

    /// <summary>
    /// A table at <paramref name="index"/> of up to <paramref name="extent"/> descriptors: its records mirrored, its
    /// pointer returned, relative to its heap as on the console (the view records start at window offset 0; a program
    /// reads an S# through a 32-bit pointer from the sampler records, prelude SamplerPtrLoad).
    /// </summary>
    [HotPath]
    public uint Table(uint index, uint extent, ulong epoch = 0, nint pipeline = 0)
    {
        uint left = Count - index;

        if (extent > left)
        {
            extent = left;
        }

        _inBind = true;
        uint changed = Mirror(index, extent, epoch, pipeline);
        _inBind = false;

        if (BindPages.Enabled)
        {
            BindPages.Bind(extent, changed);
        }

        // How much of a bind's compare finds work: records the game wrote into the heap's memory itself (the shims' own
        // writes are mirrored as they are made). Counted per run of binds, not per bind, to stay off the hot path's atomics.
        _boundRecords += extent;
        _changedAtBinds += changed;

        if (++_bindsCounted == BindsPerCount)
        {
            Interlocked.Add(ref _compared, _boundRecords);
            Interlocked.Add(ref _changed, _changedAtBinds);
            (_bindsCounted, _boundRecords, _changedAtBinds) = (0, 0, 0);
        }

        return index * _layout.RecordBytes;
    }

    /// <summary>
    /// Submission <paramref name="epoch"/> reads the <paramref name="count"/> records from <paramref name="index"/>:
    /// the descriptors of <paramref name="ring"/> they name are not handed out again before it has finished. A record
    /// with a console base is read through the address map, not through its descriptor.
    /// </summary>
    [HotPath]
    public void Touch(uint index, uint count, DescriptorRing ring, ulong epoch)
    {
        if (_ring is not null || index >= Count)
        {
            return;
        }

        if (count > Count - index)
        {
            count = Count - index;
        }

        byte* record = (byte*)Record(index);

        for (uint i = 0; i < count; i++, record += Increment)
        {
            if ((((uint*)record)[StrideDword] & HighMask) == 0)
            {
                ring.Touch(*(uint*)record, epoch);
            }
        }
    }

    [HotPath]
    private uint DesktopIndex(uint index)
    {
        if (_remap is not null)
        {
            return _remap.Map(index);
        }

        if (index >= _layout.DesktopCount)
        {
            return DescriptorRemap.Unmapped;
        }

        return index;
    }

    [HotPath]
    private void WriteRecord(uint index, uint desktop, BufferRecord buffer)
    {
        uint* record = Record(index);
        new Span<byte>(record, (int)Increment).Clear();
        record[0] = buffer.Word0(desktop);

        if (HasDesktopDword)
        {
            record[DesktopDword] = desktop;
        }

        // A record of a CPU-only heap carries its descriptor's generation: the game copies the bytes into its tables.
        if (_ring is not null && Increment > GenerationDword * sizeof(uint))
        {
            record[GenerationDword] = _ring.Generation(desktop);
        }

        record[StrideDword] = buffer.Word1;
        record[RecordsDword] = buffer.Records;
        record[FormatDword] = buffer.Word3;
        MirrorOne(index);
    }

    /// <summary>
    /// Mirrors the records that changed since they were last mirrored. Rebinding a large table is the common case and
    /// most of its records are unchanged, so the loop only compares each record's 16 bytes with its shadow (one vector
    /// compare, no bounds checks): 1,024 unchanged records took 1.14 µs before, through <see cref="MirrorOne"/> each.
    /// </summary>
    [HotPath]
    private uint Mirror(uint index, uint count, ulong epoch = 0, nint pipeline = 0)
    {
        byte* window = _window.Data;

        if (_ring is not null || window == null || index >= Count)
        {
            return 0;
        }

        if (count > Count - index)
        {
            count = Count - index;
        }

        ref UInt128 shadow = ref MemoryMarshal.GetArrayDataReference(_shadow);
        byte* record = (byte*)Record(index);
        uint changed = 0;

        for (uint i = index; i < index + count; i++, record += Increment)
        {
            ref UInt128 seen = ref Unsafe.Add(ref shadow, i);

            if (Vector128.Load(record) != Vector128.LoadUnsafe(ref Unsafe.As<UInt128, byte>(ref seen)))
            {
                Write(i, (uint*)record, ref seen, window, epoch);
                changed++;

                if (_inBind && BindPages.Enabled)
                {
                    BindPages.Changed((ulong)i * Increment);
                }
            }

            if (epoch != 0 && TableRewrites.Enabled && _layout.RecordBytes == DescriptorWindow.ViewRecordBytes)
            {
                TableRewrites.Read(i, epoch, pipeline);
            }
        }

        return changed;
    }

    /// <summary>
    /// Mirrors one changed record. Lists are recorded and submitted on many threads, and their tables overlap (a draw's
    /// reach runs into other threads' tables): the shadow and the window were written without a lock, so two threads
    /// that read different values of one record could leave the shadow at the new and the window at the old, which no
    /// later mirror repaired until the record changed again. The record is copied once under its range's lock, and
    /// shadow and window are both written from that copy.
    /// </summary>
    private void Write(uint index, uint* record, ref UInt128 seen, byte* window, ulong epoch = 0)
    {
        uint* copy = stackalloc uint[CopiedDwords];
        uint bytes = Math.Min(Increment, CopiedDwords * sizeof(uint));

        lock (_ranges[(index >> RangeShift) % (uint)_ranges.Length])
        {
            new Span<uint>(copy, CopiedDwords).Clear();
            Buffer.MemoryCopy(record, copy, CopiedDwords * sizeof(uint), bytes);
            seen = *(UInt128*)copy;
            MirrorTo(window, index, copy);
        }

        if (TableRewrites.Enabled && _layout.RecordBytes == DescriptorWindow.ViewRecordBytes)
        {
            TableRewrites.Written(index, epoch);
        }
    }

    /// <summary>
    /// A record's V# into its window mirror: dword 0 as it is for a record holding a console base address (base_hi in
    /// dword 1, the desktop index then in dword 4), else the desktop index it names (the null descriptor for none); and
    /// the desktop index after the V#.
    /// </summary>
    [HotPath]
    private void MirrorTo(byte* window, uint index, uint* record)
    {
        ulong offset = _layout.Base + ((ulong)index * _layout.RecordBytes);
        uint* mirror = (uint*)(window + offset);
        uint desktop = Valid(Desktop(record));
        uint first = desktop;

        if ((record[StrideDword] & HighMask) != 0)
        {
            first = record[0];
        }

        mirror[0] = first;
        mirror[StrideDword] = record[StrideDword];
        mirror[RecordsDword] = record[RecordsDword];
        mirror[FormatDword] = record[FormatDword];

        if (_layout.RecordBytes > DesktopDword * sizeof(uint))
        {
            mirror[DesktopDword] = desktop;
        }

        // The window is write-combined: what its view records name is kept in cached memory for the per-draw scans.
        if (_layout.RecordBytes == DescriptorWindow.ViewRecordBytes)
        {
            _window.Records.Written((uint)(offset / DescriptorWindow.ViewRecordBytes), first, record[StrideDword], record[RecordsDword], record[FormatDword]);
        }
    }

    /// <summary>The desktop index a record names: dword 4 of one holding a console base address, else dword 0.</summary>
    [HotPath]
    private uint Desktop(uint* record)
    {
        if (HasDesktopDword && (record[StrideDword] & HighMask) != 0)
        {
            return record[DesktopDword];
        }

        return record[0];
    }

    private bool HasDesktopDword => Increment > DesktopDword * sizeof(uint);

    [HotPath]
    private void MirrorOne(uint index)
    {
        byte* window = _window.Data;
        uint* record = Record(index);
        var value = *(UInt128*)record;

        if (_ring is not null || _shadow[index] == value || window == null)
        {
            return;
        }

        Write(index, record, ref _shadow[index], window, TableRewrites.Created);
    }

    /// <summary>A record's desktop index, or the null descriptor for one that names none (a null or unwritten descriptor).</summary>
    [HotPath]
    private uint Valid(uint desktop)
    {
        if (desktop < _layout.FirstDesktop || desktop >= _layout.DesktopCount)
        {
            return _layout.NullIndex;
        }

        return desktop;
    }

    [HotPath]
    private uint* Record(uint index)
    {
        return (uint*)(_title + ((ulong)index * Increment));
    }
}
