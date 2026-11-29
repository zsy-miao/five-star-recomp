// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// Upload memory for the user data of draws and dispatches (root parameter 0 of every translated program, a root CBV),
/// in 512-byte blocks. The blocks belong to the recording that took them: a list takes whole chunks of
/// <see cref="ChunkBlocks"/> blocks and keeps them until its Reset, however often the recording is submitted, and a
/// chunk is handed out again only once the recording's last submission has passed its queue's fence (at once when it
/// was never submitted). With no chunk free the ring grows by another upload buffer; a chunk taken before its fence
/// passed is counted in <see cref="ReusedEarly"/>, which must stay 0.
/// </summary>
internal sealed unsafe class UserDataRing
{
    /// <summary>128 user-data dwords, a multiple of the 256-byte CBV alignment.</summary>
    public const uint BlockBytes = CommandListBindings.UserDataDwords * sizeof(uint);

    /// <summary>Blocks a list takes at a time: 32 KiB, 64 draws that each changed their user data.</summary>
    public const uint ChunkBlocks = 64;

    /// <summary>Blocks in one upload buffer (64 MiB).</summary>
    public const uint Blocks = 131072;

    /// <summary>Upload buffers at most: half a gibibyte held by recordings not yet finished.</summary>
    public const int MaxSegments = 8;

    private const uint ChunksPerSegment = Blocks / ChunkBlocks;
    private const int MaxChunks = (int)(MaxSegments * ChunksPerSegment);

    /// <summary>D3D12_RESOURCE_STATE_GENERIC_READ, the state of upload buffers.</summary>
    private const int GenericRead = 0xAC3;

    /// <summary>Distinct fences one reclaim asks for their completed value.</summary>
    private const int FenceCache = 8;

    private static long _reusedEarly;

    [ThreadStatic]
    private static ulong t_lastAddress;

    private readonly Func<UserDataSegment> _grow;
    private readonly UserDataSegment[] _segments = new UserDataSegment[MaxSegments];

    /// <summary>The chunk after each chunk in its chain (a list's chunks, or a retired recording's); ids are 1-based.</summary>
    private readonly uint[] _after = new uint[MaxChunks + 1];
    private readonly uint[] _free = new uint[MaxChunks];
    private readonly RetiredBlocks[] _retired = new RetiredBlocks[MaxChunks];
    private readonly object _gate = new();
    private int _segmentCount;
    private int _freeCount;
    private int _retiredCount;
    private long _taken;

    /// <param name="grow">Another upload buffer of <see cref="Blocks"/> blocks; one without data when none can be made.</param>
    public UserDataRing(Func<UserDataSegment> grow)
    {
        _grow = grow;
    }

    /// <summary>Chunks taken before the fence of the recording that held them had passed, over every ring: 0 unless memory ran out.</summary>
    public static long ReusedEarly => Interlocked.Read(ref _reusedEarly);

    /// <summary>The GPU address of the block this thread uploaded last: the user data of the draw it recorded last.</summary>
    public static ulong LastAddress => t_lastAddress;

    /// <summary>Blocks handed to lists so far, in whole chunks.</summary>
    public long Sequence => Interlocked.Read(ref _taken) * ChunkBlocks;

    /// <summary>"user-data ring: ..." for the sample line.</summary>
    public string Summary
    {
        get
        {
            lock (_gate)
            {
                return string.Create(CultureInfo.InvariantCulture, $"user-data ring: {_taken} chunks of {ChunkBlocks} blocks taken, {_segmentCount} buffers, {_retiredCount} recordings waiting for their fence, {ReusedEarly} chunks reused before it");
            }
        }
    }

    /// <summary>The ring on <paramref name="device"/>; null when the first upload buffer cannot be made.</summary>
    public static UserDataRing? Create(nint device)
    {
        var ring = new UserDataRing(() => Segment(device));

        lock (ring._gate)
        {
            if (!ring.Grow())
            {
                return null;
            }
        }

        return ring;
    }

    /// <summary>
    /// Whether the block at <paramref name="address"/> still starts with <paramref name="uploaded"/>
    /// (<c>--snapshot-self-check</c>; a read of write-combined memory, slow).
    /// </summary>
    public bool Holds(ulong address, ReadOnlySpan<uint> uploaded)
    {
        if ((uint)uploaded.Length > CommandListBindings.UserDataDwords || !Locate(address, out int segment, out ulong offset))
        {
            return false;
        }

        return new ReadOnlySpan<uint>(_segments[segment].Data + offset, uploaded.Length).SequenceEqual(uploaded);
    }

    /// <summary>The upload buffer holding the block at <paramref name="address"/> and the block's offset in it (a debug readback copies it); false outside the ring.</summary>
    public bool Locate(ulong address, out nint buffer, out ulong offset)
    {
        bool found = Locate(address, out int segment, out offset);
        buffer = found ? _segments[segment].Buffer : 0;

        return found;
    }

    /// <summary>
    /// Copies the first <paramref name="dwords"/> of one block of user data into a block of <paramref name="list"/>'s
    /// recording and returns the block's GPU address; 0 when no memory is left. A root signature uses few of the 128
    /// dwords (its base SGPR plus its parameters'), and the copy goes to write-combined memory: copying 32 dwords
    /// instead of 128 took an upload from 115 ns to 95 ns (D3D12XUploadBenchmarks).
    /// </summary>
    [HotPath]
    public ulong Upload(XboxObject* list, uint* userData, uint dwords)
    {
        ulong address = Reserve(list, 1, out byte* data);
        uint bytes = BlockBytes;

        if (data == null)
        {
            return 0;
        }

        if (dwords < CommandListBindings.UserDataDwords)
        {
            bytes = dwords * sizeof(uint);
        }

        Buffer.MemoryCopy(userData, data, BlockBytes, bytes);
        t_lastAddress = address;

        return address;
    }

    /// <summary>
    /// <paramref name="blocks"/> consecutive blocks (at most <see cref="ChunkBlocks"/>) of <paramref name="list"/>'s
    /// recording for the CPU to fill (<paramref name="data"/>, write only: the ring is write-combined) and their GPU
    /// address; 0 and null when no memory is left (<see cref="IndirectBatch"/>'s job tables).
    /// </summary>
    [HotPath]
    public ulong Reserve(XboxObject* list, uint blocks, out byte* data)
    {
        var held = ListUserBlocks.Of(list);
        data = null;

        if (held->Head == 0 || held->Used + blocks > ChunkBlocks)
        {
            uint chunk = blocks > ChunkBlocks ? 0 : Take();

            if (chunk == 0)
            {
                return 0;
            }

            _after[chunk] = held->Head;
            held->Head = chunk;
            held->Used = 0;
        }

        uint index = held->Head - 1;
        var segment = _segments[index / ChunksPerSegment];
        ulong offset = ((ulong)(index % ChunksPerSegment) * ChunkBlocks + held->Used) * BlockBytes;
        held->Used += blocks;
        data = segment.Data + offset;

        return segment.Gpu + offset;
    }

    /// <summary>
    /// <paramref name="list"/> starts a new recording (its Reset): the blocks of the last one are free once that
    /// recording's last submission has finished, which <see cref="ListSubmission"/> names; at once when it never ran.
    /// </summary>
    [HotPath]
    public void Release(XboxObject* list)
    {
        var held = ListUserBlocks.Of(list);
        var submission = ListSubmission.Of((nint)list);
        uint head = held->Head;
        *held = default;

        if (head == 0)
        {
            return;
        }

        Retire(head, submission->Fence != 0 && submission->ResetSince == 0, submission->Fence, submission->Value);
    }

    /// <summary>The chain from <paramref name="head"/> is free at once, or waits for its recording's last submission when that <paramref name="ran"/>.</summary>
    private void Retire(uint head, bool ran, nint fence, ulong value)
    {
        lock (_gate)
        {
            if (!ran || SubmissionFences.Passed(fence, value))
            {
                Free(head);
            }
            else
            {
                _retired[_retiredCount++] = new RetiredBlocks(head, fence, value);
            }
        }
    }

    /// <summary>A free chunk: one whose recording has finished, else one of a new buffer, else the oldest waiting (counted); 0 for none.</summary>
    private uint Take()
    {
        lock (_gate)
        {
            if (_freeCount == 0)
            {
                Reclaim();
            }

            if (_freeCount == 0 && !Grow() && _retiredCount != 0)
            {
                Interlocked.Increment(ref _reusedEarly);
                Free(_retired[0].Head);
                _retiredCount--;
                Array.Copy(_retired, 1, _retired, 0, _retiredCount);
            }

            if (_freeCount == 0)
            {
                return 0;
            }

            _taken++;

            return _free[--_freeCount];
        }
    }

    /// <summary>Frees the chunks of every retired recording whose fence has passed.</summary>
    [HotPath]
    private void Reclaim()
    {
        nint* fences = stackalloc nint[FenceCache];
        ulong* completed = stackalloc ulong[FenceCache];
        int known = 0;
        int kept = 0;

        for (int i = 0; i < _retiredCount; i++)
        {
            var retired = _retired[i];
            int at = 0;

            while (at < known && fences[at] != retired.Fence)
            {
                at++;
            }

            if (at == known && known < FenceCache)
            {
                fences[known] = retired.Fence;
                completed[known++] = SubmissionFences.Completed(retired.Fence);
            }

            if (at < known && completed[at] >= retired.Value)
            {
                Free(retired.Head);
            }
            else
            {
                _retired[kept++] = retired;
            }
        }

        _retiredCount = kept;
    }

    /// <summary>Puts the chain of chunks from <paramref name="head"/> on the free stack.</summary>
    [HotPath]
    private void Free(uint head)
    {
        while (head != 0 && _freeCount < _free.Length)
        {
            uint next = _after[head];
            _after[head] = 0;
            _free[_freeCount++] = head;
            head = next;
        }
    }

    /// <summary>Another upload buffer, its chunks free; false at <see cref="MaxSegments"/> or when none can be made.</summary>
    private bool Grow()
    {
        if (_segmentCount == MaxSegments)
        {
            return false;
        }

        var segment = _grow();

        if (segment.Data == null)
        {
            return false;
        }

        uint first = (uint)_segmentCount * ChunksPerSegment;
        _segments[_segmentCount++] = segment;

        // The lowest chunk on top: a ring that never needs a second buffer walks the first from its start.
        for (uint chunk = ChunksPerSegment; chunk != 0; chunk--)
        {
            _free[_freeCount++] = first + chunk;
        }

        return true;
    }

    private bool Locate(ulong address, out int segment, out ulong offset)
    {
        for (segment = 0; segment < Volatile.Read(ref _segmentCount); segment++)
        {
            offset = address - _segments[segment].Gpu;

            if (offset < (ulong)Blocks * BlockBytes)
            {
                return true;
            }
        }

        offset = 0;

        return false;
    }

    private static UserDataSegment Segment(nint device)
    {
        int state = GenericRead;
        var properties = GpuUploadHeaps.For(device, new HeapProperties { Type = HeapProperties.Upload }, ref state);
        nint buffer = DesktopCalls.CreateBuffer(device, properties, (ulong)Blocks * BlockBytes, 0, state);
        byte* data = buffer == 0 ? null : DesktopCalls.Map(buffer);

        if (data == null)
        {
            return default;
        }

        return new UserDataSegment(buffer, data, DesktopCalls.GpuAddress(buffer));
    }
}
