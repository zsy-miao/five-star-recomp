// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// Desktop descriptors of the shader-visible view heap handed out in turn, for descriptors the game writes into its
/// CPU-only view heaps. Every write takes fresh descriptors, so a record the game copied earlier keeps naming the view
/// it copied (the console copies descriptor bytes) until the ring comes round to its descriptor again, about every 18
/// presents in the world. With <see cref="Pinning"/> a descriptor whose own record in a CPU-only heap still names it is
/// passed over then (w991: 59,565 runs of 5.7 million taken). Each descriptor handed out gets a generation, which the
/// record carries (<see cref="ShaderVisibleHeap"/>), so a copy that outlived its descriptor can be told. Lock-free.
/// </summary>
internal sealed class DescriptorRing
{
    private readonly uint _first;
    private readonly uint _size;
    private readonly ShaderVisibleHeap?[] _owners;
    private readonly uint[] _ownerIndices;
    private readonly uint[] _generations;
    private uint _next;
    private int _generation;
    private long _passedOver;
    private long _forced;
    private long _taken;

    /// <param name="first">The desktop index of the ring's first descriptor.</param>
    /// <param name="size">Descriptors in the ring.</param>
    public DescriptorRing(uint first, uint size)
    {
        _first = first;
        _size = size;
        _owners = new ShaderVisibleHeap?[size];
        _ownerIndices = new uint[size];
        _generations = new uint[size];
    }

    /// <summary>Whether a descriptor still named by its own record is passed over (<c>--ring-pinning</c>, off by default).</summary>
    public static bool Pinning { get; set; }

    /// <summary>"N descriptors taken (L laps), P passed over as still named, F taken although named" for the sample line.</summary>
    public string Summary => $"descriptor ring: {Interlocked.Read(ref _taken)} taken ({Interlocked.Read(ref _taken) / _size} laps of {_size}), {Interlocked.Read(ref _passedOver)} runs passed over as still named by their records, {Interlocked.Read(ref _forced)} taken although named";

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

        uint tries = _size / count;

        while (true)
        {
            uint begin = Claim(count);

            if (tries != 0 && Pinning && Named(begin, count))
            {
                tries--;
                Interlocked.Increment(ref _passedOver);

                continue;
            }

            if (tries == 0)
            {
                Interlocked.Increment(ref _forced);
            }

            Own(begin, count, owner, index);

            return _first + begin;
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

    /// <summary>Whether a record that was given one of the slots still names it.</summary>
    [HotPath]
    private bool Named(uint begin, uint count)
    {
        for (uint slot = begin; slot < begin + count; slot++)
        {
            var owner = Volatile.Read(ref _owners[slot]);

            if (owner is not null && owner.Names(_ownerIndices[slot], _first + slot))
            {
                return true;
            }
        }

        return false;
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
            Volatile.Write(ref _owners[begin + i], owner);
            Volatile.Write(ref _generations[begin + i], (uint)generation);
        }
    }
}
