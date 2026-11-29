// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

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
    private readonly Func<ulong, uint, nint> _source;
    private readonly Dictionary<ulong, int> _bySource = [];
    private readonly List<ConstantCopy> _copies = [];
    private readonly byte[] _seen = GC.AllocateUninitializedArray<byte>((int)Capacity, pinned: true);
    private readonly object _gate = new();
    private byte* _data;
    private bool _failed;
    private ulong _next;
    private long _swept = -1;
    private long _refreshed;

    /// <param name="create">The buffer's <see cref="Capacity"/> bytes, made for the first copy; 0 when they cannot be.</param>
    /// <param name="source">Where the CPU reads console address and size now; 0 when it cannot.</param>
    public ConstantCopies(Func<nint> create, Func<ulong, uint, nint> source)
    {
        _create = create;
        _source = source;
    }

    /// <summary>Copies dropped while views might still read them (the buffer was full), over every instance.</summary>
    public static long ReusedEarly => Interlocked.Read(ref _reusedEarly);

    /// <summary>Copies found changed at a submission after their view was made.</summary>
    public static long Rewritten => Interlocked.Read(ref _rewritten);

    /// <summary>"constant copies: ..." for the sample line.</summary>
    public string Summary
    {
        get
        {
            lock (_gate)
            {
                return string.Create(CultureInfo.InvariantCulture, $"constant copies: {_copies.Count} sources in {_next >> KibibyteShift} KiB, read again {_refreshed} times, {Rewritten} had changed since their view, {ReusedEarly} dropped while live");
            }
        }
    }

    /// <summary>
    /// The address of the copy of <paramref name="size"/> bytes at console <paramref name="address"/> (rounded up to
    /// <paramref name="rounded"/>), read now; 0 when the source cannot be read or no buffer can be made.
    /// </summary>
    public ulong Copy(ulong address, uint size, uint rounded, long present)
    {
        byte* source = (byte*)_source(address, size);

        if (source == null || rounded > Capacity || rounded < size)
        {
            return 0;
        }

        lock (_gate)
        {
            if (_data == null && !Create())
            {
                return 0;
            }

            if (!_bySource.TryGetValue(address, out int index) || _copies[index].Bytes < size)
            {
                index = Add(address, size, rounded);
            }

            var copy = _copies[index];
            _copies[index] = copy.At(present);
            Buffer.MemoryCopy(source, _data + copy.Offset, rounded, size);
            new ReadOnlySpan<byte>(source, (int)size).CopyTo(_seen.AsSpan((int)copy.Offset));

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

                if (all || copy.Present + RecentPresents >= present)
                {
                    Again(copy);
                }
            }
        }
    }

    [HotPath]
    private void Again(ConstantCopy copy)
    {
        byte* source = (byte*)_source(copy.Source, copy.Bytes);

        if (source == null)
        {
            return;
        }

        var now = new ReadOnlySpan<byte>(source, (int)copy.Bytes);
        var seen = _seen.AsSpan((int)copy.Offset, (int)copy.Bytes);
        _refreshed++;

        if (!now.SequenceEqual(seen))
        {
            now.CopyTo(seen);

            // From the cached copy: the game may write the source on while it is read.
            seen.CopyTo(new Span<byte>(_data + copy.Offset, (int)copy.Bytes));
            Interlocked.Increment(ref _rewritten);
        }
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
}
