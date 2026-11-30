// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Copies of constants a view reads at an address no desktop buffer covers (XMem pages of the game's constant pools,
/// <see cref="XboxDescriptorMethods"/>). The console GPU reads such constants when the list runs; the copy is made when
/// the view is, so the game rewriting them later went unseen. Each source address has one copy, in an upload buffer the
/// address table covers, and every submission reads the sources again: those a view was made over in the last
/// <see cref="RecentPresents"/> presents each time, all of them once a present. A copy that changed is counted
/// (<see cref="Rewritten"/>: constants the GPU would have read stale). The buffer starting over while copies are live
/// is counted in <see cref="ReusedEarly"/>, which must stay 0.
/// <para>
/// A source in one page of the page store is read from the store's view of it, found once and checked at each read by
/// the frame still mapped there (one table lookup); any other source through <see cref="IConstantSource.TryRead"/>.
/// Neither reads the game's own views, which another thread may unmap meanwhile.
/// </para>
/// </summary>
internal sealed unsafe class ConstantCopies
{
    /// <summary>Bytes of copies.</summary>
    public const ulong Capacity = 16UL << 20;

    /// <summary>Presents after a view was made over a source during which every submission reads it again.</summary>
    public const long RecentPresents = 2;

    private const int KibibyteShift = 10;

    private static long _reusedEarly;
    private static long _rewritten;

    private readonly Func<nint> _create;
    private readonly IConstantSource _source;
    private readonly Dictionary<ulong, int> _bySource = [];
    private readonly List<ConstantCopy> _copies = [];
    private readonly byte[] _seen = GC.AllocateUninitializedArray<byte>((int)Capacity, pinned: true);
    private readonly object _gate = new();
    private byte[] _scratch = [];
    private byte* _data;
    private bool _failed;
    private ulong _next;
    private long _swept = -1;
    private ReadCounts _store;
    private ReadCounts _other;
    private long _resolved;
    private long _unreadable;

    /// <param name="create">The buffer's <see cref="Capacity"/> bytes, made for the first copy; 0 when they cannot be.</param>
    /// <param name="source">Where the sources are read.</param>
    public ConstantCopies(Func<nint> create, IConstantSource source)
    {
        _create = create;
        _source = source;
    }

    /// <summary>Copies dropped while views might still read them (the buffer was full), over every instance.</summary>
    public static long ReusedEarly => Interlocked.Read(ref _reusedEarly);

    /// <summary>Copies found changed at a submission after their view was made.</summary>
    public static long Rewritten => Interlocked.Read(ref _rewritten);

    /// <summary>"constant copies: ..." for the sample line: the sources, the re-reads of each kind and their time.</summary>
    public string Summary
    {
        get
        {
            lock (_gate)
            {
                int inStore = _copies.Count(copy => copy.Frame != 0);

                return string.Create(CultureInfo.InvariantCulture, $"constant copies: {_copies.Count} sources ({inStore} in page-store pages) in {_next >> KibibyteShift} KiB, read again {_store.Reads + _other.Reads} times ({_store.Describe("from the page store")}, {_other.Describe("otherwise")}, {_resolved} looked up again after their page changed, {_unreadable} unreadable), {Rewritten} had changed since their view, {ReusedEarly} dropped while live");
            }
        }
    }

    /// <summary>
    /// The address of the copy of <paramref name="size"/> bytes at console <paramref name="address"/> (rounded up to
    /// <paramref name="rounded"/>), read now; 0 when the source cannot be read or no buffer can be made.
    /// </summary>
    public ulong Copy(ulong address, uint size, uint rounded, long present)
    {
        if (rounded > Capacity || rounded < size)
        {
            return 0;
        }

        lock (_gate)
        {
            if (_scratch.Length < size)
            {
                _scratch = GC.AllocateUninitializedArray<byte>((int)Math.Max(size, (uint)_scratch.Length << 1), pinned: true);
            }

            if (_data == null && !Create())
            {
                return 0;
            }

            var found = new ConstantCopy(address, size, 0, present);

            if (_source.TryResolve(address, size, out nint window, out nint cpu, out ulong frame))
            {
                found = found.In(window, cpu, frame);
            }

            var now = Current(found);

            if (now.IsEmpty)
            {
                return 0;
            }

            if (!_bySource.TryGetValue(address, out int index) || _copies[index].Bytes < size)
            {
                index = Add(address, size, rounded);
            }

            var copy = _copies[index].At(present).In(found.Window, found.Cpu, found.Frame);
            _copies[index] = copy;
            now.CopyTo(new Span<byte>(_data + copy.Offset, (int)size));
            now.CopyTo(_seen.AsSpan((int)copy.Offset));

            return (ulong)(_data + copy.Offset);
        }
    }

    /// <summary>Before a submission at <paramref name="present"/>: the sources are read again (see the class).</summary>
    [HotPath]
    public void Refresh(long present)
    {
        if (_copies.Count != 0)
        {
            Again(present);
        }
    }

    private void Again(long present)
    {
        lock (_gate)
        {
            bool all = _swept != present;
            _swept = present;

            for (int i = 0; i < _copies.Count; i++)
            {
                var copy = _copies[i];

                // A source whose page is gone is looked for once a present, not at every submission.
                if (all || (copy.Present + RecentPresents >= present && (!copy.Paged || copy.Frame != 0)))
                {
                    Again(i);
                }
            }
        }
    }

    /// <summary>One source read again, timed by its kind.</summary>
    [HotPath]
    private void Again(int index)
    {
        long start = Stopwatch.GetTimestamp();

        if (ReadAgain(index))
        {
            _store.Add(start);
        }
        else
        {
            _other.Add(start);
        }
    }

    /// <summary>Reads one source again; whether it was read from the page store.</summary>
    [HotPath]
    private bool ReadAgain(int index)
    {
        var copy = _copies[index];

        // A page-store source whose page was remapped is found again; one unmapped since its view keeps its copy.
        if (copy.Paged && (copy.Frame == 0 || _source.FrameAt(copy.Cpu) != copy.Frame))
        {
            copy = Resolve(copy);
            _copies[index] = copy;
        }

        var now = Current(copy);

        if (now.IsEmpty)
        {
            return false;
        }

        var seen = _seen.AsSpan((int)copy.Offset, (int)copy.Bytes);

        if (!now.SequenceEqual(seen))
        {
            now.CopyTo(seen);
            now.CopyTo(new Span<byte>(_data + copy.Offset, (int)copy.Bytes));
            Interlocked.Increment(ref _rewritten);
        }

        return copy.Frame != 0;
    }

    /// <summary>The source of <paramref name="copy"/> in the page store again after its page changed; frame 0 when it is not there now.</summary>
    private ConstantCopy Resolve(ConstantCopy copy)
    {
        _resolved++;

        if (_source.TryResolve(copy.Source, copy.Bytes, out nint window, out nint cpu, out ulong frame))
        {
            return copy.In(window, cpu, frame);
        }

        return copy.In(0, 0, 0);
    }

    /// <summary>
    /// The source's bytes now: the page store's view itself, or read into the scratch buffer (under the gate); empty when
    /// they cannot be read. The scratch buffer is grown by <see cref="Copy"/> only, so a submission allocates nothing.
    /// </summary>
    [HotPath]
    private ReadOnlySpan<byte> Current(ConstantCopy copy)
    {
        if (copy.Frame != 0)
        {
            return new ReadOnlySpan<byte>((void*)copy.Window, (int)copy.Bytes);
        }

        bool read;

        fixed (byte* scratch = _scratch)
        {
            read = _source.TryRead(copy.Source, copy.Bytes, scratch);
        }

        if (!read)
        {
            _unreadable++;

            return ReadOnlySpan<byte>.Empty;
        }

        return _scratch.AsSpan(0, (int)copy.Bytes);
    }

    /// <summary>A new copy's place; the buffer starts over when it is full (counted: views may still read the old copies).</summary>
    private int Add(ulong address, uint size, uint rounded)
    {
        if (_next + rounded > Capacity)
        {
            Interlocked.Add(ref _reusedEarly, _copies.Count);
            _copies.Clear();
            _bySource.Clear();
            _next = 0;
        }

        _copies.Add(new ConstantCopy(address, size, _next, 0));
        _bySource[address] = _copies.Count - 1;
        _next += rounded;

        return _copies.Count - 1;
    }

    private bool Create()
    {
        if (_failed)
        {
            return false;
        }

        _data = (byte*)_create();
        _failed = _data == null;

        return !_failed;
    }

    /// <summary>Re-reads of one kind and the time they took, compare and copy included.</summary>
    private struct ReadCounts
    {
        private const double MillisecondsPerSecond = 1000.0;

        public long Reads { get; private set; }

        private long Ticks { get; set; }

        [HotPath]
        public void Add(long start)
        {
            Reads++;
            Ticks += Stopwatch.GetTimestamp() - start;
        }

        public readonly string Describe(string kind)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Reads} {kind} in {Ticks * MillisecondsPerSecond / Stopwatch.Frequency:F0} ms");
        }
    }
}
