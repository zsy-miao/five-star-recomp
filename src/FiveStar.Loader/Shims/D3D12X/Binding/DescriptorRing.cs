// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// Desktop descriptors of the shader-visible view heap handed out in turn, for descriptors the game writes into its
/// CPU-only view heaps. Every write takes fresh descriptors, so a record the game copied earlier keeps naming the view
/// it copied (the console copies descriptor bytes) until the ring comes round to its descriptor again, about every 18
/// presents in the world. A descriptor is passed over then while it may still be read: while its own record in a
/// CPU-only heap names it (w991: 59,565 runs of 5.7 million taken), while a recording opened before the ring first
/// found that record written over is not yet submitted (it may hold a copy, <see cref="OpenRecordings"/>), and until the last
/// submission that read a table record naming it (<see cref="Touch"/>) has passed its queue's fence
/// (<see cref="SubmissionEpochs"/>). When a whole lap is held only by such recordings that hold is given up for
/// <see cref="HoldPresents"/> presents and the runs taken so are counted apart. A
/// run taken although its record names it or a submission in flight reads it is counted in <see cref="ReusedEarly"/>,
/// which must stay 0. Each descriptor handed out gets a generation, which the record carries (<see cref="ShaderVisibleHeap"/>),
/// so a copy that outlived its descriptor can be told. Lock-free.
/// </summary>
internal sealed class DescriptorRing
{
    private readonly uint _first;
    private readonly uint _size;
    private readonly ShaderVisibleHeap?[] _owners;
    private readonly uint[] _ownerIndices;
    private readonly uint[] _generations;

    /// <summary>One past the submission number at which the ring found the slot's record written over; 0 while it is not known to be.</summary>
    private readonly ulong[] _released;

    /// <summary>The last submission that read a record naming the slot (<see cref="SubmissionEpochs"/>).</summary>
    private readonly ulong[] _read;

    /// <summary>The present up to which open recordings do not hold descriptors: a whole lap was held by them.</summary>
    private long _relaxedUntil;
    private long _heldShort;
    private uint _next;
    private int _generation;
    private long _passedOver;
    private long _forced;
    private long _taken;
    private static long _reusedEarly;

    /// <param name="first">The desktop index of the ring's first descriptor.</param>
    /// <param name="size">Descriptors in the ring.</param>
    public DescriptorRing(uint first, uint size)
    {
        _first = first;
        _size = size;
        _owners = new ShaderVisibleHeap?[size];
        _ownerIndices = new uint[size];
        _generations = new uint[size];

        _released = new ulong[size];
        _read = new ulong[size];
    }

    /// <summary>Presents for which the hold for open recordings is given up once a whole lap was held by it.</summary>
    public const long HoldPresents = 2;

    /// <summary>Runs taken although a record or a submission in flight might still read them, over every ring: 0 unless the ring is too small.</summary>
    public static long ReusedEarly => Interlocked.Read(ref _reusedEarly);

    /// <summary>"N descriptors taken (L laps), P passed over as still read, F taken although read" for the sample line.</summary>
    public string Summary => $"descriptor ring: {Interlocked.Read(ref _taken)} taken ({Interlocked.Read(ref _taken) / _size} laps of {_size}), {Interlocked.Read(ref _passedOver)} runs passed over as still named or read, {Interlocked.Read(ref _heldShort)} taken although a recording opened before their record was written over was not yet submitted (a whole lap held so), {Interlocked.Read(ref _forced)} taken before their fence";

    /// <summary>
    /// A submission of epoch <paramref name="epoch"/> reads a table record that names desktop descriptor
    /// <paramref name="desktop"/>: inside the ring it is not handed out again before that submission has finished.
    /// </summary>
    [HotPath]
    public void Touch(uint desktop, ulong epoch)
    {
        uint slot = desktop - _first;

        if (slot < _size && Volatile.Read(ref _read[slot]) < epoch)
        {
            Volatile.Write(ref _read[slot], epoch);
        }
    }

    /// <summary>The generation of the descriptor at desktop index <paramref name="desktop"/> now; 0 outside the ring or before its first use.</summary>
    public uint Generation(uint desktop)
    {
        uint slot = desktop - _first;

        if (slot >= _size)
        {
            return 0;
        }

        return Volatile.Read(ref _generations[slot]);
    }

    /// <summary>
    /// <paramref name="count"/> consecutive desktop indices for the records from <paramref name="index"/> of
    /// <paramref name="owner"/>, with a new generation; <see cref="DescriptorRemap.Unmapped"/> when the ring is smaller.
    /// </summary>
    [HotPath]
    public uint Next(uint count, ShaderVisibleHeap? owner = null, uint index = 0)
    {
        if (count == 0 || count > _size)
        {
            return DescriptorRemap.Unmapped;
        }

        bool relaxed = Volatile.Read(ref _relaxedUntil) > SubmissionEpochs.Present;
        uint tries = _size / count;

        while (true)
        {
            uint begin = Claim(count);

            if (tries != 0 && Held(begin, count, relaxed))
            {
                tries--;
                Interlocked.Increment(ref _passedOver);

                continue;
            }

            if (tries == 0 && !relaxed)
            {
                // A whole lap held: more views than the ring holds were written inside the hold (a load).
                relaxed = true;
                tries = _size / count;
                Volatile.Write(ref _relaxedUntil, SubmissionEpochs.Present + HoldPresents);

                continue;
            }

            Taken(tries == 0, relaxed);
            Own(begin, count, owner, index);

            return _first + begin;
        }
    }

    /// <summary>Counts a run taken although held (<paramref name="forced"/>) or with the hold for open recordings given up (<paramref name="relaxed"/>).</summary>
    [HotPath]
    private void Taken(bool forced, bool relaxed)
    {
        if (forced)
        {
            Interlocked.Increment(ref _forced);
            Interlocked.Increment(ref _reusedEarly);
        }
        else if (relaxed)
        {
            Interlocked.Increment(ref _heldShort);
        }
    }

    /// <summary>The next <paramref name="count"/> slots in turn.</summary>
    [HotPath]
    private uint Claim(uint count)
    {
        while (true)
        {
            uint start = Volatile.Read(ref _next);
            uint begin = start;
            uint end = start + count;

            if (end > _size)
            {
                begin = 0;
                end = count;
            }

            if (Interlocked.CompareExchange(ref _next, end, start) == start)
            {
                return begin;
            }
        }
    }

    /// <summary>
    /// Whether one of the slots may still be read: its record names it, a recording opened before it was first found
    /// written over (now, when not seen before) is not yet submitted (not looked at when <paramref name="relaxed"/>),
    /// or a submission that read it is in flight.
    /// </summary>
    [HotPath]
    private bool Held(uint begin, uint count, bool relaxed)
    {
        ulong passed = SubmissionEpochs.Passed;
        ulong oldest = ulong.MaxValue;

        if (!relaxed)
        {
            oldest = OpenRecordings.Oldest();
        }

        bool held = false;

        for (uint slot = begin; slot < begin + count; slot++)
        {
            var owner = Volatile.Read(ref _owners[slot]);

            if (owner is null)
            {
                continue;
            }

            if (owner.Names(_ownerIndices[slot], _first + slot))
            {
                held = true;

                continue;
            }

            ulong released = Volatile.Read(ref _released[slot]);

            if (released == 0)
            {
                released = SubmissionEpochs.Begun + 1;
                Volatile.Write(ref _released[slot], released);
            }

            // A recording opened before the record was found written over and not yet submitted may hold a copy.
            held |= oldest < released || Volatile.Read(ref _read[slot]) > passed;
        }

        return held;
    }

    [HotPath]
    private void Own(uint begin, uint count, ShaderVisibleHeap? owner, uint index)
    {
        Interlocked.Add(ref _taken, count);

        for (uint i = 0; i < count; i++)
        {
            int generation = Interlocked.Increment(ref _generation);

            if (generation == 0)
            {
                generation = Interlocked.Increment(ref _generation);
            }

            _ownerIndices[begin + i] = index + i;
            Volatile.Write(ref _released[begin + i], 0);
            Volatile.Write(ref _read[begin + i], 0);
            Volatile.Write(ref _owners[begin + i], owner);
            Volatile.Write(ref _generations[begin + i], (uint)generation);
        }
    }
}
