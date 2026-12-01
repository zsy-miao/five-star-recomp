// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using Vortice.Direct3D12;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// The upload slots of fills that should not wait for the GPU (a game thread's fills from memory; the zero fills): a
/// fill takes any slot whose copy has finished, and a new slot is made while the pool is within its caps, so the thread
/// making a texture waits for a copy only at a cap. With rings of 4 and of 32 slots the game threads of one load
/// waited 29.7 s for the copy that had their slot before, while those copies waited their turn on the graphics engine.
/// The copies and their order are the same. Every member is called under the uploader's lock.
/// </summary>
internal sealed class UploadSlotPool
{
    private readonly List<UploadSlot> _slots = [];
    private readonly int _least;
    private int _most;

    /// <summary>
    /// A pool that makes <paramref name="least"/> slots whatever their upload buffers hold, and up to
    /// <paramref name="most"/> while those buffers, with the fill's, stay within <paramref name="byteCap"/> bytes.
    /// </summary>
    public UploadSlotPool(int least, int most, ulong byteCap)
    {
        _least = least;
        _most = most;
        ByteCap = byteCap;
    }

    /// <summary>The bytes of upload buffers past which no slot is made beyond the least.</summary>
    public ulong ByteCap { get; set; }

    public int Count => _slots.Count;

    /// <summary>The most slots it held.</summary>
    public int Peak { get; private set; }

    /// <summary>The fills that waited for a copy because the pool was at a cap.</summary>
    public long CapWaits { get; private set; }

    public IReadOnlyList<UploadSlot> Slots => _slots;

    /// <summary>The bytes of its slots' upload buffers.</summary>
    public ulong Bytes
    {
        get
        {
            ulong bytes = 0;

            foreach (var slot in _slots)
            {
                bytes += slot.Size;
            }

            return bytes;
        }
    }

    /// <summary>
    /// The slot for a fill needing <paramref name="needed"/> bytes of upload buffer, the fence having reached
    /// <paramref name="completed"/>: one whose copy finished and whose buffer is large enough; else none and
    /// <paramref name="make"/>, when the pool may grow (never with <paramref name="reuse"/>, unless it is empty); else a
    /// finished one, whose buffer the fill grows; else the one whose copy is oldest, which the fill waits for. None and
    /// no <paramref name="make"/>: other fills hold every slot. The slots whose copies finished let their textures go
    /// into <paramref name="targets"/> and <paramref name="sources"/> (<see cref="UploadSlot.Detach"/>).
    /// </summary>
    public UploadSlot? Take(ulong completed, ulong needed, bool reuse, List<ID3D12Resource> targets, List<nint> sources, out bool make)
    {
        UploadSlot? fits = null;
        UploadSlot? finished = null;
        UploadSlot? oldest = null;
        ulong bytes = 0;

        foreach (var slot in _slots)
        {
            bytes += slot.Size;

            if (slot.Busy)
            {
                continue;
            }

            if (slot.Fence > completed)
            {
                oldest = Older(oldest, slot);

                continue;
            }

            slot.Detach(targets, sources);
            finished ??= slot;

            // The smallest buffer that holds the fill: a large one is kept for a large fill.
            if (slot.Size >= needed && (fits is null || slot.Size < fits.Size))
            {
                fits = slot;
            }
        }

        make = fits is null && MayGrow(bytes + needed, reuse);

        if (fits is not null || make)
        {
            return fits;
        }

        if (finished is null && oldest is not null)
        {
            CapWaits++;
        }

        return finished ?? oldest;
    }

    public void Add(UploadSlot slot)
    {
        _slots.Add(slot);
        Peak = Math.Max(Peak, _slots.Count);
    }

    public void Remove(UploadSlot slot)
    {
        _slots.Remove(slot);
    }

    /// <summary>The desktop refused a new slot's upload buffer: the pool makes no more slots than it has, or than its least.</summary>
    public void Freeze()
    {
        _most = Math.Max(_slots.Count, _least);
    }

    public void Clear()
    {
        _slots.Clear();
    }

    private static UploadSlot Older(UploadSlot? oldest, UploadSlot slot)
    {
        if (oldest is null || slot.Fence < oldest.Fence)
        {
            return slot;
        }

        return oldest;
    }

    /// <summary>Whether a slot may be made when the upload buffers would then hold <paramref name="bytes"/>.</summary>
    private bool MayGrow(ulong bytes, bool reuse)
    {
        if (_slots.Count == 0)
        {
            return true;
        }

        if (reuse || _slots.Count >= _most)
        {
            return false;
        }

        return _slots.Count < _least || bytes <= ByteCap;
    }
}
