// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Loader.Shims.D3D12X.Binding;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Memory for command-list slot 148, the console's upload allocator (size, alignment): the caller writes the bytes on
/// the CPU and passes the same pointer to the GPU as an address (XboxBvhBuilder.dll 0x180020ed6 then 0x180020f99,
/// a root SRV). One persistently mapped upload buffer, made on the first allocation, whose CPU range is entered in
/// the address table as a console GPU range, so the pointer translates to the buffer's desktop address. Allocations
/// run round the buffer and belong to the recording of the list that asked: the buffer comes round to a piece only
/// after that list's Reset and once the recording's last submission has passed its queue's fence. An allocation that
/// would need a piece still held returns null, as the console's does when its memory is used up, and is counted.
/// </summary>
internal sealed unsafe class UploadArena
{
    /// <summary>Bytes in the ring.</summary>
    public const ulong Capacity = 32UL * Mebibyte;

    private const ulong Mebibyte = 1UL << 20;

    /// <summary>Pieces held at a time.</summary>
    private const int MaxPieces = 4096;

    private static long _refused;

    private readonly Func<nint> _create;
    private readonly UploadPiece[] _pieces = new UploadPiece[MaxPieces];
    private readonly object _gate = new();
    private byte* _data;
    private bool _failed;
    private ulong _next;
    private int _head;
    private int _count;
    private long _allocations;

    /// <param name="create">The ring's <see cref="Capacity"/> bytes, made on the first allocation; 0 when they cannot be.</param>
    public UploadArena(Func<nint> create)
    {
        _create = create;
    }

    /// <summary>Allocations refused because the ring had come round to memory a recording still holds, over every arena.</summary>
    public static long Refused => Interlocked.Read(ref _refused);

    /// <summary>Pieces handed out again before their recording's fence had passed: none, by construction (a held piece refuses the allocation).</summary>
    public static long ReusedEarly => 0;

    /// <summary>"upload ring: ..." for the sample line.</summary>
    public string Summary
    {
        get
        {
            lock (_gate)
            {
                return string.Create(CultureInfo.InvariantCulture, $"upload ring: {_allocations} allocations, {_count} pieces held, {Refused} refused as still held");
            }
        }
    }

    /// <summary>
    /// <paramref name="size"/> bytes aligned to <paramref name="alignment"/> (a power of two, 0 or 1 for none) for the
    /// recording of <paramref name="list"/>; null when the request does not fit the ring, the memory it would take is
    /// still held or the buffer cannot be made.
    /// </summary>
    public byte* Allocate(XboxObject* list, ulong size, ulong alignment)
    {
        ulong align = Math.Max(alignment, 1);

        if (size == 0 || size > Capacity || (align & (align - 1)) != 0 || size + align > Capacity)
        {
            return null;
        }

        lock (_gate)
        {
            if (_data == null && !Create())
            {
                return null;
            }

            ulong start = (_next + align - 1) & ~(align - 1);

            if (start + size > Capacity)
            {
                start = 0;
            }

            DropFinished();

            if (_count == MaxPieces || !Fits(start, size))
            {
                Interlocked.Increment(ref _refused);

                return null;
            }

            _pieces[(_head + _count++) % MaxPieces] = new UploadPiece(start, (nint)list);
            ListUserBlocks.Of(list)->Uploads++;
            _next = start + size;
            _allocations++;

            return _data + start;
        }
    }

    /// <summary>
    /// <paramref name="list"/> starts a new recording (its Reset): the pieces of the last one are free once that
    /// recording's last submission has finished, which <see cref="ListSubmission"/> names; at once when it never ran.
    /// </summary>
    [HotPath]
    public void Release(XboxObject* list)
    {
        var held = ListUserBlocks.Of(list);

        if (held->Uploads == 0)
        {
            return;
        }

        held->Uploads = 0;
        var submission = ListSubmission.Of((nint)list);
        nint fence = 0;

        if (submission->ResetSince == 0)
        {
            fence = submission->Fence;
        }

        Retire((nint)list, fence, submission->Value);
    }

    /// <summary>The pieces of <paramref name="list"/> are free once <paramref name="fence"/> reaches <paramref name="value"/> (no fence: now).</summary>
    private void Retire(nint list, nint fence, ulong value)
    {
        lock (_gate)
        {
            for (int i = 0; i < _count; i++)
            {
                ref UploadPiece piece = ref _pieces[(_head + i) % MaxPieces];

                if (piece.List == list && !piece.Released)
                {
                    piece = piece.Release(fence, value);
                }
            }
        }
    }

    /// <summary>Drops the oldest pieces whose recordings have finished.</summary>
    private void DropFinished()
    {
        while (_count != 0 && _pieces[_head].Released && SubmissionFences.Passed(_pieces[_head].Fence, _pieces[_head].Value))
        {
            _head = (_head + 1) % MaxPieces;
            _count--;
        }
    }

    /// <summary>Whether <paramref name="size"/> bytes at <paramref name="start"/> lie outside the held pieces, which run from the oldest's start round to <see cref="_next"/>.</summary>
    private bool Fits(ulong start, ulong size)
    {
        if (_count == 0)
        {
            return true;
        }

        ulong oldest = _pieces[_head].Start;

        if (_next > oldest)
        {
            return start >= _next || start + size <= oldest;
        }

        return start >= _next && start + size <= oldest;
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
