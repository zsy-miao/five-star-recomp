// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Binding;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// The loader's own memory a submission reads belongs to its recording: user-data blocks, upload pieces and ring
/// descriptors come round again only after the fence of the submission that read them, and constants copied for a
/// view are read again at each submission.
/// </summary>
[Collection(CopyLifetimeState.Name)]
public sealed unsafe class CopyLifetimeTests : IDisposable
{
    private const int Slots = 16;
    private const int CompletedSlot = 8;
    private const ulong RingGpu = 0x1000_0000;
    private const ulong LastRun = 7;
    private const uint Marker = 0xC0FFEE;
    private const uint RingFirst = 100;
    private const uint RingSize = 8;
    private const uint Views = 4;
    private const uint ViewBytes = 32;
    private const ulong Source = 0x4000;
    private const uint ConstantBytes = 64;
    private const uint ConstantRounded = 256;
    private const uint SamplerTableSgpr = 16;

    private static ulong _completed;

    private readonly nint* _vtable = (nint*)NativeMemory.AllocZeroed(Slots, (nuint)sizeof(nint));
    private readonly nint* _fence = (nint*)NativeMemory.AllocZeroed(1, (nuint)sizeof(nint));
    private readonly List<nint> _memory = [];

    public CopyLifetimeTests()
    {
        _vtable[CompletedSlot] = (nint)(delegate* unmanaged<nint, ulong>)&Completed;
        *_fence = (nint)_vtable;
        _completed = 0;
        SubmissionEpochs.Reset();
        OpenRecordings.Clear();
    }

    public void Dispose()
    {
        foreach (nint memory in _memory)
        {
            NativeMemory.Free((void*)memory);
        }

        NativeMemory.Free(_fence);
        NativeMemory.Free(_vtable);
        SubmissionEpochs.Reset();
    }

    [Fact]
    public void A_recording_keeps_its_user_data_while_other_recordings_come_and_go()
    {
        long before = UserDataRing.ReusedEarly;
        var ring = Ring(segments: 2);
        var kept = List();
        var other = List();

        uint* data = stackalloc uint[CommandListBindings.UserDataDwords];
        *data = Marker;
        ulong block = ring.Upload(kept, data, 1);
        *data = 0;

        // Other recordings, each finished before the next, take more blocks than one buffer holds.
        for (uint i = 0; i < UserDataRing.Blocks + UserDataRing.ChunkBlocks; i++)
        {
            ring.Upload(other, data, 1);

            if (i % UserDataRing.ChunkBlocks == 0)
            {
                ring.Release(other);
            }
        }

        uint expected = Marker;
        Assert.True(ring.Holds(block, new ReadOnlySpan<uint>(&expected, 1)));
        Assert.Equal(before, UserDataRing.ReusedEarly);
    }

    [Fact]
    public void User_data_blocks_come_round_only_after_the_fence_of_the_recordings_last_submission()
    {
        long before = UserDataRing.ReusedEarly;
        var ring = Ring(segments: 1);
        var first = List();
        var second = List();
        uint* data = stackalloc uint[CommandListBindings.UserDataDwords];
        ulong block = ring.Upload(first, data, 1);

        // The recording was submitted and its list reset while the submission is still in flight.
        *ListSubmission.Of((nint)first) = new ListSubmission { Fence = (nint)_fence, Value = LastRun };
        ring.Release(first);
        var taken = new HashSet<ulong>();

        for (uint i = 0; i < UserDataRing.Blocks - UserDataRing.ChunkBlocks; i++)
        {
            taken.Add(ring.Upload(second, data, 1));
        }

        Assert.DoesNotContain(block, taken);
        Assert.Equal(before, UserDataRing.ReusedEarly);

        // Finished: the next chunk is the first recording's.
        _completed = LastRun;
        Assert.Equal(block, ring.Upload(second, data, 1));
        Assert.Equal(before, UserDataRing.ReusedEarly);
    }

    [Fact]
    public void A_chunk_taken_before_its_fence_because_no_memory_is_left_is_counted()
    {
        long before = UserDataRing.ReusedEarly;
        var ring = Ring(segments: 1);
        var first = List();
        var second = List();

        uint* data = stackalloc uint[CommandListBindings.UserDataDwords];
        ring.Upload(first, data, 1);
        *ListSubmission.Of((nint)first) = new ListSubmission { Fence = (nint)_fence, Value = LastRun };
        ring.Release(first);

        for (uint i = 0; i < UserDataRing.Blocks; i++)
        {
            ring.Upload(second, data, 1);
        }

        Assert.Equal(before + 1, UserDataRing.ReusedEarly);
    }

    /// <summary>
    /// A program reads SGPRs its root signature has no parameter for (the ped pixel programs their sampler table at s16,
    /// past the root signature's last and past the 16 dwords it rounds up to): the block of a draw holds the list's
    /// zeros there, not what the recording that had the block before left.
    /// </summary>
    [Fact]
    public void A_block_taken_again_holds_nothing_of_its_last_recording_in_the_sgprs_past_the_root_signature()
    {
        var ring = Ring(segments: 1);
        var first = List();
        var second = List();

        var layout = default(RootLayout);
        layout.Count = 1;
        layout.Kinds[0] = (byte)RootParameterKind.Constants;
        layout.Sizes[0] = (byte)(SamplerTableSgpr - UserData.GraphicsBase);

        // A recording that never ran left every dword of its block set.
        uint* stale = stackalloc uint[CommandListBindings.UserDataDwords];
        new Span<uint>(stale, CommandListBindings.UserDataDwords).Fill(Marker);
        ulong block = ring.Upload(first, stale, CommandListBindings.UserDataDwords);
        ring.Release(first);

        var bindings = (CommandListBindings*)Memory((nuint)sizeof(CommandListBindings));
        bindings->GraphicsLayout = &layout;
        UserData.Write(bindings, false, 0, 0, Marker);
        Assert.Equal(block, ring.Upload(second, bindings->Graphics, UserData.Used(bindings, false)));

        Assert.True(UserData.Used(bindings, false) > SamplerTableSgpr);
        Assert.True(ring.Holds(block, new ReadOnlySpan<uint>(bindings->Graphics, (int)UserData.GraphicsDwords)));
        Assert.Equal(0u, bindings->Graphics[SamplerTableSgpr]);
    }

    [Fact]
    public void An_upload_piece_is_not_handed_out_again_while_its_recording_can_run()
    {
        nint memory = Memory((nuint)UploadArena.Capacity);
        var arena = new UploadArena(() => memory);
        var list = List();
        ulong half = UploadArena.Capacity / 2;

        Assert.True(arena.Allocate(list, half, 1) != null);
        Assert.True(arena.Allocate(list, half, 1) != null);
        Assert.True(arena.Allocate(list, half, 1) == null);

        // Reset after a submission still in flight: held until its fence.
        *ListSubmission.Of((nint)list) = new ListSubmission { Fence = (nint)_fence, Value = LastRun };
        arena.Release(list);
        Assert.True(arena.Allocate(list, half, 1) == null);

        _completed = LastRun;
        Assert.True(arena.Allocate(list, half, 1) == (byte*)memory);
    }

    [Fact]
    public void A_ring_descriptor_a_submission_read_is_kept_until_that_submission_has_finished()
    {
        var ring = new DescriptorRing(RingFirst, RingSize);
        nint title = Memory(RingSize * ViewBytes);
        var owner = new ShaderVisibleHeap(title, RingSize, ViewBytes, 0, DescriptorWindow.ViewRecords(RingFirst + RingSize), null, new DescriptorWindow(new FiveStar.Loader.Diagnostics.LoaderLog(TextWriter.Null, null, false)), ring);
        long before = DescriptorRing.ReusedEarly;

        // Four views written into a CPU-only heap, whose records the game then writes over: nothing names their descriptors.
        for (uint i = 0; i < Views; i++)
        {
            Assert.Equal(RingFirst + i, ring.Next(1, owner, i));
        }

        // A recording is open; a submission reads a table record that still names the second one.
        const nint recording = 0x1234;
        OpenRecordings.Reset(recording);
        ulong epoch = SubmissionEpochs.Begin();
        ring.Touch(RingFirst + 1, epoch);
        SubmissionEpochs.End(epoch, (nint)_fence, LastRun);

        // The ring comes round and finds the records written over: the open recording may still hold copies.
        Assert.DoesNotContain(Sweep(ring), desktop => desktop < RingFirst + Views);

        // Once it is submitted the descriptors are free, but for the one the unfinished submission reads.
        OpenRecordings.Submitted(recording);
        var taken = Sweep(ring);
        Assert.Contains(RingFirst, taken);
        Assert.DoesNotContain(RingFirst + 1, taken);

        _completed = LastRun;
        SubmissionEpochs.End(SubmissionEpochs.Begin(), 0, 0);
        Assert.Contains(RingFirst + 1, Sweep(ring));
        Assert.Equal(before, DescriptorRing.ReusedEarly);
    }

    /// <summary>Both kinds of source: one page of the page store (read from its view, checked by frame) and any other.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Constants_rewritten_after_their_view_was_made_are_read_again_at_the_submission(bool paged)
    {
        nint memory = Memory((nuint)ConstantCopies.Capacity);
        nint source = Memory(ConstantRounded);
        nint moved = Memory(ConstantRounded);
        var pages = new ConstantPages(Source, source, paged);
        var copies = new ConstantCopies(() => memory, pages);
        *(uint*)source = 1;

        ulong copy = copies.Copy(Source, ConstantBytes, ConstantRounded, present: 1);
        Assert.Equal(1u, *(uint*)copy);

        // The game writes the constants after it made the view; a second view of them shares the copy.
        *(uint*)source = 2;
        copies.Refresh(present: 1);
        Assert.Equal(2u, *(uint*)copy);
        Assert.Equal(copy, copies.Copy(Source, ConstantBytes, ConstantRounded, present: 1));

        // Long after the view, still once a present.
        *(uint*)source = Marker;
        copies.Refresh(present: 100);
        Assert.Equal(Marker, *(uint*)copy);

        // The game unmapped the source after the view (a submission that read it through the old pointer faulted): the
        // copy keeps what it had, and a new view of it gets none.
        pages.Unmap();
        *(uint*)source = 3;
        copies.Refresh(present: 101);
        Assert.Equal(Marker, *(uint*)copy);
        Assert.Equal(0ul, copies.Copy(Source, ConstantBytes, ConstantRounded, present: 101));

        // Another frame mapped there later: read from where the store holds it now.
        *(uint*)moved = 4;
        pages.Map(moved);
        copies.Refresh(present: 102);
        Assert.Equal(4u, *(uint*)copy);
    }

    [Fact]
    public void A_list_reset_while_its_recording_runs_leaves_its_scratch_to_that_recording()
    {
        const nint buffer = 0x5150;
        const ulong bytes = 65536;
        var pool = new IndirectBufferPool();
        var list = List();
        var scratch = ListIndirectScratch.Of(list);
        (scratch->Buffer, scratch->Bytes, scratch->Used) = (buffer, bytes, 512);

        // Reset after a submission still in flight: the list no longer writes the buffer, and no other list gets it.
        *ListSubmission.Of((nint)list) = new ListSubmission { Fence = (nint)_fence, Value = LastRun };
        Assert.True(IndirectBufferPool.StillRuns(ListSubmission.Of((nint)list)));
        long retired = IndirectBufferPool.Scratch.Retired;
        IndirectClamp.Reset(list);
        Assert.Equal((0, retired + 1), (scratch->Buffer, IndirectBufferPool.Scratch.Retired));

        pool.Retire(buffer, bytes, (nint)_fence, LastRun);
        Assert.Equal(0, pool.Take(bytes, out _));

        // Finished: the buffer is free for any recording; a list reset then keeps its own.
        _completed = LastRun;
        Assert.Equal(buffer, pool.Take(bytes, out ulong size));
        Assert.Equal(bytes, size);
        scratch->Buffer = buffer;
        IndirectClamp.Reset(list);
        Assert.Equal(buffer, scratch->Buffer);

        // The list's own hand-in above goes the same way (and leaves the shared pool as the test found it).
        Assert.Equal(buffer, IndirectBufferPool.Scratch.Take(bytes, out _));
    }

    [Fact]
    public void A_mesh_draw_runs_on_the_games_own_records_only_while_no_work_was_skipped_for_a_pending_pipeline()
    {
        const nint pipeline = 0x7711;
        const nint pending = 0x9001;
        const nint held = 0x9002;
        var texts = FiveStar.Loader.Shims.D3D12X.Pipelines.SkippedPipelines.Texts;
        bool enhanced = ClampBarriers.Enhanced;

        try
        {
            IndirectDirect.Reset();
            ClampBarriers.Enhanced = true;

            FiveStar.Loader.Shims.D3D12X.Pipelines.SkippedPipelines.Texts = ["bvh_"];
            QueueProgress.Name(pipeline, "PS_DeferredTextured + MS_VS_TransformD");
            var list = List();
            RectangleListState.Of(list)->Pipeline = pipeline;
            var mesh = new IndirectCall(0x5190, IndirectClamp.MeshKind, 12, 1, 0x1000);

            Assert.True(IndirectDirect.Takes(list, mesh, 0x10, 0));
            Assert.False(IndirectDirect.Takes(list, mesh with { Kind = IndirectClamp.DispatchKind }, 0x10, 0));
            Assert.False(IndirectDirect.Takes(list, mesh, 0x10, 0x20));

            // A pass held in every frame does not count; a pipeline still being built does, for the presents after it.
            IndirectDirect.Skipped(held, "bvh_skinning~CSComputeSkinning");
            Assert.True(IndirectDirect.Takes(list, mesh, 0x10, 0));
            IndirectDirect.Skipped(pending, "meshlet_culling~CS_BatchCullInitArgs");
            Assert.False(IndirectDirect.Takes(list, mesh, 0x10, 0));

            SubmissionEpochs.Present += IndirectDirect.QuietPresents + 1;
            Assert.True(IndirectDirect.Takes(list, mesh, 0x10, 0));
        }
        finally
        {
            FiveStar.Loader.Shims.D3D12X.Pipelines.SkippedPipelines.Texts = texts;
            ClampBarriers.Enhanced = enhanced;
            IndirectDirect.Reset();
        }
    }

    /// <summary>
    /// The test's one constant source at console <c>address</c>, held at <c>memory</c>: in a page of the page store
    /// (<c>paged</c>; a new frame for each mapping) or elsewhere, read through <see cref="TryRead"/>.
    /// </summary>
    private sealed class ConstantPages(ulong address, nint memory, bool paged) : IConstantSource
    {
        private const nint Cpu = 0x7000;

        private nint _memory = memory;
        private ulong _frame = 1;

        public void Unmap()
        {
            _memory = 0;
            _frame = 0;
        }

        public void Map(nint memory)
        {
            _memory = memory;
            _frame = 2;
        }

        public bool TryResolve(ulong at, ulong size, out nint window, out nint cpu, out ulong frame)
        {
            (window, cpu, frame) = (0, 0, 0);

            if (!paged || at != address || _frame == 0)
            {
                return false;
            }

            (window, cpu, frame) = (_memory, Cpu, _frame);

            return true;
        }

        public ulong FrameAt(nint cpu)
        {
            return _frame;
        }

        public bool TryRead(ulong at, ulong size, byte* destination)
        {
            if (paged || at != address || _memory == 0)
            {
                return false;
            }

            Buffer.MemoryCopy((void*)_memory, destination, size, size);

            return true;
        }
    }

    /// <summary>The descriptors the ring hands out over one lap.</summary>
    private static List<uint> Sweep(DescriptorRing ring)
    {
        var taken = new List<uint>();

        for (uint i = 0; i < RingSize; i++)
        {
            taken.Add(ring.Next(1, null, 0));
        }

        return taken;
    }

    private UserDataRing Ring(int segments)
    {
        int made = 0;

        return new UserDataRing(() =>
        {
            if (made == segments)
            {
                return default;
            }

            ulong bytes = (ulong)UserDataRing.Blocks * UserDataRing.BlockBytes;

            return new UserDataSegment(0, (byte*)Memory((nuint)bytes), RingGpu + ((ulong)made++ * bytes));
        });
    }

    private XboxObject* List()
    {
        return (XboxObject*)Memory(XboxInterfaces.CommandListObjectSize);
    }

    private nint Memory(nuint bytes)
    {
        nint memory = (nint)NativeMemory.AllocZeroed(bytes);
        _memory.Add(memory);

        return memory;
    }

    /// <summary>ID3D12Fence::GetCompletedValue.</summary>
    [UnmanagedCallersOnly]
    private static ulong Completed(nint self)
    {
        return _completed;
    }
}
