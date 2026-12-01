// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Shims.Xg;
using Vortice.Direct3D12;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Fills a desktop texture from console memory: each subresource is detiled with its XG layout
/// (<see cref="XgCopier.From"/>) into an upload buffer at the desktop's copyable footprint and copied into the texture
/// on a private direct queue between transitions out of and back into its resting state. The caller does not wait for
/// the GPU: an upload takes one of <see cref="Slots"/> slots (list, allocator, upload buffer, a reference to the
/// texture), waiting only when that slot's previous upload has not finished, and every game submission first has its
/// queue wait on the GPU for the uploads before it (<see cref="OrderBefore"/>). The slot keeps the texture alive until
/// its copy is done, so a texture retired and released right after its fill is not freed under the copy. Waiting on
/// the CPU for each upload held the game's threads for a fifth of a frame (texture views created per frame, CPU-mapped
/// textures refreshed per frame). A fill the desktop refuses (no memory for the upload buffer: it is system memory,
/// which heaps over the game's sections share, docs/d3d12x-binding.md) or whose slot does not come free fails without an
/// exception: the uploader is called from the game's threads, and an exception there ended the process (0xE0434352).
/// The failed slot is dropped, and the next fill on it makes a new one.
/// <para>
/// The lock covers taking a slot and submitting its copy; waiting for the slot's previous copy, detiling into its upload
/// buffer and recording its list run outside it, on the caller's thread, so fills from several threads (the refresh worker's settle, the frame's check
/// of CPU-mapped textures) detile at once and only the GPU copies queue in turn. A slot being filled is busy: a fill that
/// comes round to it waits for it.
/// </para>
/// <para>
/// A game thread's fills and the zero fills do not take the ring's slots but those of a pool each
/// (<see cref="UploadSlotPool"/>): any slot whose copy has finished, or a new one within the pool's caps, so the thread
/// that makes a texture does not wait for an earlier copy's turn on the GPU. The copies and their order are the same.
/// </para>
/// </summary>
internal sealed unsafe class GpuTextureUploader : IDisposable
{
    /// <summary>
    /// The slots only fills on a game thread take (a texture made, filled before the game's call returns) that are made
    /// whatever their upload buffers hold; more are made within <see cref="GamePoolBytes"/> (<see cref="UploadSlotPool"/>).
    /// In one boot's load the game threads spent 11.2 s waiting for a slot and 12.5 s for its previous copy behind the
    /// refresh worker's uploads, whose threads waited 247 s for slots between them.
    /// </summary>
    internal const int GameSlots = 4;

    /// <summary>The game threads' slots at most: each holds a list and an allocator besides its upload buffer.</summary>
    internal const int MaxGameSlots = 256;

    /// <summary>
    /// The slots only zero fills take (<see cref="UploadZeros"/>) at most, on the game threads' queue: they hold no upload
    /// buffer, only a list and an allocator, so a game thread making textures over memory not written yet (14 of a load's
    /// 18 GB of fills at creation) waits for a copy only when this many are still running.
    /// </summary>
    internal const int MaxZeroSlots = 512;

    /// <summary>
    /// The upload buffers of the game threads' slots together (256 MiB), past which a fill there takes a slot it has to
    /// wait for instead of a new one: upload buffers are system memory the heaps over the game's sections share (issue #13).
    /// </summary>
    internal const ulong GamePoolBytes = 256UL << 20;

    /// <summary>D3D12_RESOURCE_STATE_COPY_DEST (d3d12.h).</summary>
    private const int CopyDestState = 0x400;

    /// <summary>ID3D12CommandQueue::Wait (d3d12.h).</summary>
    private const int QueueWaitSlot = 15;

    /// <summary>ID3D12GraphicsCommandList: Dispatch, SetPipelineState, SetComputeRootSignature, SetComputeRoot32BitConstants, SetComputeRootShaderResourceView, SetComputeRootUnorderedAccessView (d3d12.h).</summary>
    private const int DispatchSlot = 14;
    private const int SetPipelineStateSlot = 25;
    private const int SetComputeRootSignatureSlot = 29;
    private const int SetComputeConstantsSlot = 35;
    private const int SetComputeShaderResourceSlot = 39;
    private const int SetComputeUnorderedAccessSlot = 41;

    private const ulong DwordBytes = 4;

    /// <summary>Subresources one upload handles: 15 mips times the array slices XG lays out (docs/xg.md).</summary>
    private const int MaxSubresources = XgLimits.MaxMips * 64;

    /// <summary>Uploads in flight at most.</summary>
    private const int Slots = 16;

    /// <summary>The largest subresource a zero fill takes from the zero buffer in video memory; larger ones are filled from the CPU.</summary>
    private const ulong MaxZeroBytes = 256UL << 20;

    /// <summary>The zero buffer's size at least, so small fills do not grow it step by step.</summary>
    private const ulong MinZeroBytes = 16UL << 20;

    /// <summary>Waits between device checks while a slot's upload runs, up to about a minute.</summary>
    private const int WaitMilliseconds = 100;
    private const int MaxWaits = 600;

    /// <summary>An upload buffer past this (32 MiB) is not kept for fills that need less.</summary>
    private const ulong LargeStaging = 32UL << 20;

    /// <summary>This thread's footprints of the fill it is making (several threads fill at once).</summary>
    [ThreadStatic]
    private static Footprints? _layout;

    /// <summary>Why this thread's last fill failed.</summary>
    [ThreadStatic]
    private static string? _failure;

    /// <summary>This thread's textures and buffers of slots whose copies finished, let go once it has left the lock.</summary>
    [ThreadStatic]
    private static List<ID3D12Resource>? _finishedTargets;

    [ThreadStatic]
    private static List<nint>? _finishedSources;

    private readonly object _gate = new();
    private long _stagingBytes;
    private long _stagingPeak;
    private readonly UploadSlot?[] _slots = new UploadSlot?[Slots];
    private readonly UploadSlotPool _gamePool = new(GameSlots, MaxGameSlots, GamePoolBytes);
    private readonly UploadSlotPool _zeroPool = new(0, MaxZeroSlots, ulong.MaxValue);
    private readonly List<ID3D12Resource> _outgrownZeros = [];
    private readonly AutoResetEvent _completed = new(false);
    private ID3D12Device? _device;
    private ID3D12CommandQueue? _queue;
    private ID3D12Fence? _fence;

    /// <summary>The queue and fence of the game threads' fills (<see cref="GameSlots"/>), apart from the refresh worker's.</summary>
    private ID3D12CommandQueue? _gameQueue;
    private ID3D12Fence? _gameFence;
    private ulong _gameSubmitted;
    private int _next;
    private ID3D12Resource? _zeros;
    private ulong _zeroBytes;
    private ulong _submitted;
    private bool _disposed;

    /// <summary>Makes the upload buffer of a size; the desktop's committed upload buffer (tests make it fail).</summary>
    public Func<ID3D12Device, ulong, ID3D12Resource> CreateStaging { get; set; } = UploadBuffer;

    /// <summary>Why this thread's last fill failed, or null (a fill on this thread, so concurrent fills do not mix them up).</summary>
#pragma warning disable CA1822 // An instance member: callers ask the uploader they filled through.
    public string? Failure => _failure;
#pragma warning restore CA1822

    /// <summary>Copies <paramref name="source"/> (the texture's console bytes) into <paramref name="texture"/>; false when it cannot.</summary>
    public bool Upload(nint device, GpuTexture texture, byte* source, bool[]? only = null)
    {
        _failure = null;
        TextureUploadProfile.Begin();
        var layout = _layout ??= new Footprints();
        Fill? fill;

        try
        {
            fill = Prepare(device, texture, layout);
        }
        catch (Exception exception) when (Expected(exception))
        {
            _failure = exception.Message;

            return false;
        }

        if (fill is null)
        {
            return false;
        }

        try
        {
            Detile(texture, source, fill.Slot.Data, fill.Count, only, layout);
            TextureUploadProfile.Mark(TextureUploadProfile.Detile);
            Record(fill.Slot, fill.Resource, texture.State, fill.Count, only, layout);
            DebugLayer.GpuTimings.OwnEnd(fill.Slot.List.NativePointer);
            fill.Slot.List.Close();
            TextureUploadProfile.Mark(TextureUploadProfile.Record);
        }
        catch (Exception exception) when (Expected(exception))
        {
            _failure = exception.Message;
            Abandon(fill);

            return false;
        }

        bool submitted = Finish(fill, texture);
        TextureUploadProfile.Mark(TextureUploadProfile.Submit);

        return Uploaded(texture, submitted);
    }

    /// <summary>
    /// Fills <paramref name="texture"/> (one subresource) on the GPU straight from game memory: the detile program reads
    /// each of <paramref name="runs"/> where the address map has it and writes the slot's scratch buffer in video memory
    /// at the copy footprint, which is then copied into the texture, on the same queue and fence as the uploads from the
    /// CPU. The slot holds a reference on each run's buffer until the copy is done. False when it cannot (the caller
    /// fills from the CPU then).
    /// </summary>
    public bool UploadDetiled(nint device, GpuTexture texture, List<DetileRun> runs, in GpuDetileShape shape)
    {
        _failure = null;

        if (!GpuDetileProgram.Ready(device, out nint root, out nint pipeline))
        {
            _failure = "no GPU detile program";

            return false;
        }

        TextureUploadProfile.Begin();
        var layout = _layout ??= new Footprints();
        Fill? fill;

        try
        {
            fill = Prepare(device, texture, layout, onGpu: true);
        }
        catch (Exception exception) when (Expected(exception))
        {
            _failure = exception.Message;

            return false;
        }

        if (fill is null)
        {
            return false;
        }

        try
        {
            RecordDetile(fill, texture.State, runs, shape, layout, (root, pipeline));
            DebugLayer.GpuTimings.OwnEnd(fill.Slot.List.NativePointer);
            fill.Slot.List.Close();
            TextureUploadProfile.Mark(TextureUploadProfile.Record);
        }
        catch (Exception exception) when (Expected(exception))
        {
            _failure = exception.Message;
            Abandon(fill);

            return false;
        }

        bool submitted = Finish(fill, texture);
        TextureUploadProfile.Mark(TextureUploadProfile.Submit);

        return Uploaded(texture, submitted);
    }

    /// <summary>
    /// Fills every subresource of <paramref name="texture"/> with zeros, copied on the GPU from a zeroed buffer in video
    /// memory (<see cref="ZeroBuffer"/>): what a fill from memory nothing has written yet uploads, without reading,
    /// hashing or detiling it and without the upload buffer's trip over the bus. False when it cannot (a subresource past
    /// <see cref="MaxZeroBytes"/>, or as <see cref="Upload"/>); the caller fills from the CPU then.
    /// </summary>
    public bool UploadZeros(nint device, GpuTexture texture)
    {
        _failure = null;
        TextureUploadProfile.Begin();
        var layout = _layout ??= new Footprints();
        Fill? fill;

        try
        {
            fill = Prepare(device, texture, layout, zeros: true);
        }
        catch (Exception exception) when (Expected(exception))
        {
            _failure = exception.Message;

            return false;
        }

        if (fill is null)
        {
            return false;
        }

        try
        {
            var zeros = ZeroBuffer(layout, fill.Count);

            if (zeros is null)
            {
                Abandon(fill);

                return false;
            }

            RecordZeros(fill, zeros, texture.State, layout);
            DebugLayer.GpuTimings.OwnEnd(fill.Slot.List.NativePointer);
            fill.Slot.List.Close();
            TextureUploadProfile.Mark(TextureUploadProfile.Record);
        }
        catch (Exception exception) when (Expected(exception))
        {
            _failure = exception.Message;
            Abandon(fill);

            return false;
        }

        bool submitted = Finish(fill, texture);
        TextureUploadProfile.Mark(TextureUploadProfile.Submit);

        return Uploaded(texture, submitted);
    }

    /// <summary>Counts a submitted fill on the texture (<see cref="GpuTexture.Uploads"/>); passes <paramref name="submitted"/> on.</summary>
    private static bool Uploaded(GpuTexture texture, bool submitted)
    {
        if (submitted)
        {
            Interlocked.Increment(ref texture.Uploads);
        }

        return submitted;
    }

    /// <summary>The exceptions a fill reports as its failure instead of letting them reach the game's thread.</summary>
    private static bool Expected(Exception exception)
    {
        return exception is SharpGen.Runtime.SharpGenException or InvalidOperationException or TimeoutException;
    }

    /// <summary>
    /// Before the game's lists run on desktop queue <paramref name="queue"/>: the queue waits on the GPU for every upload
    /// submitted so far, so the lists read the new bytes. Nothing when none is still running.
    /// </summary>
    [HotPath]
    public void OrderBefore(nint queue)
    {
        // No lock: a fill holds it while it waits for a slot, and submissions must not queue behind that.
        WaitOn(queue, Volatile.Read(ref _fence), Volatile.Read(ref _submitted));
        WaitOn(queue, Volatile.Read(ref _gameFence), Volatile.Read(ref _gameSubmitted));
    }

    /// <summary>Has <paramref name="queue"/> wait on the GPU for <paramref name="fence"/> to reach <paramref name="submitted"/>, when it has not yet.</summary>
    [HotPath]
    private static void WaitOn(nint queue, ID3D12Fence? fence, ulong submitted)
    {
        if (submitted == 0 || fence is null || fence.CompletedValue >= submitted)
        {
            return;
        }

        _ = ((delegate* unmanaged<nint, nint, ulong, int>)Native.ComObject.Slot(queue, QueueWaitSlot))(queue, fence.NativePointer, submitted);
        TextureUploadProfile.GpuWait();
    }

    /// <summary>Waits for the uploads still running (not past a device removal or the wait limit) and drops the slots.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            // A fill detiling outside the lock still holds its slot: it sees the uploader disposed and lets it go.
            while (AllSlots().Any(slot => slot.Busy))
            {
                Monitor.Wait(_gate);
            }

            bool finished = TryWaitFor(_fence, Volatile.Read(ref _submitted)) & TryWaitFor(_gameFence, Volatile.Read(ref _gameSubmitted));

            // A slot whose copy may still run is left alone: freeing its buffers or texture under the GPU is worse than a leak at exit.
            if (finished)
            {
                AllSlots().ToList().ForEach(slot => slot.Dispose());
            }

            Array.Clear(_slots);
            _gamePool.Clear();
            _zeroPool.Clear();

            if (finished)
            {
                _zeros?.Dispose();
                _outgrownZeros.ForEach(zeros => zeros.Dispose());
                _queue?.Dispose();
                _gameQueue?.Dispose();
                _device?.Dispose();
            }

            // The fences are not released: a game thread's submission may be reading them in OrderBefore (no lock there).
            Volatile.Write(ref _fence, null);
            Volatile.Write(ref _gameFence, null);
            _queue = null;
            _gameQueue = null;
            _device = null;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// The texture's reference, its footprints in <paramref name="layout"/> and a busy slot with an upload buffer of their
    /// size; null when the texture cannot be filled or the uploader is disposed (nothing held then). Only taking the slot
    /// is under the lock: waiting for the slot's previous copy, resetting its list and growing its upload buffer are not,
    /// as the slot is busy and no other fill takes it. With the wait under the lock every fill queued behind one slot's
    /// GPU copy, and one boot's game thread spent a tenth of its samples waiting for the lock.
    /// </summary>
    private Fill? Prepare(nint device, GpuTexture texture, Footprints layout, bool onGpu = false, bool zeros = false)
    {
        if (!Opened(device))
        {
            return null;
        }

        Marshal.AddRef(texture.Desktop);
        var resource = new ID3D12Resource(texture.Desktop);
        int count;
        ulong total;

        try
        {
            count = Subresources(texture, resource, layout, out total);
        }
        catch
        {
            resource.Dispose();

            throw;
        }

        // On the GPU: one subresource, into a scratch buffer of whole rows.
        if (count == 0 || (onGpu && count != 1))
        {
            resource.Dispose();

            return null;
        }

        if (onGpu)
        {
            total = (ulong)layout.Placed[0].Footprint.RowPitch * layout.Rows[0];
        }

        // Zeros come from the zero buffer: the slot's upload buffer stays as it is.
        if (zeros)
        {
            total = 0;
        }

        TextureUploadProfile.Mark(TextureUploadProfile.Layout);

        return Reserved(resource, count, total, onGpu, zeros);
    }

    /// <summary>A busy slot for the fill of <paramref name="resource"/>, ready for its copies; null when the uploader is disposed.</summary>
    private Fill? Reserved(ID3D12Resource resource, int count, ulong total, bool onGpu, bool zeros)
    {
        var kind = KindOf(zeros);
        bool retry = false;
        Fill? fill = null;

        // A second round only after the desktop refused a new pooled slot its upload buffer: on a slot the pool has.
        do
        {
            var (slot, created) = Reserve(kind, total, reuse: retry);
            TextureUploadProfile.Mark(TextureUploadProfile.Slot);

            if (slot is null)
            {
                resource.Dispose();

                return null;
            }

            try
            {
                Ready(slot, created, total, onGpu);
                fill = new Fill(slot, resource, count);
            }
            catch (Exception exception) when (created && !retry && slot.Kind != UploadSlotKind.Shared && Expected(exception))
            {
                // A new pooled slot's upload buffer was refused: the fill takes one of the slots its pool has, if any.
                retry = Unreserve(slot, drop: true, again: true);

                if (!retry)
                {
                    resource.Dispose();

                    throw;
                }
            }
            catch
            {
                // Nothing of this slot runs on the GPU: the texture is let go, and the slot is dropped for a new one (its list
                // may be open), or left as it was when its previous copy did not finish.
                resource.Dispose();
                _ = Unreserve(slot, drop: !slot.Waiting, again: false);

                throw;
            }
        }
        while (fill is null);

        return fill;
    }

    /// <summary>The slots a fill takes: a zero fill's, a game thread's (<see cref="GameSlots"/>), or the shared ring's.</summary>
    private static UploadSlotKind KindOf(bool zeros)
    {
        if (zeros)
        {
            return UploadSlotKind.Zero;
        }

        if (TextureUploadProfile.OnGameThread)
        {
            return UploadSlotKind.Game;
        }

        return UploadSlotKind.Shared;
    }

    /// <summary>
    /// A slot of <paramref name="kind"/> for a fill of <paramref name="total"/> bytes, made busy under the lock (a new
    /// one when there is none yet, or when its pool may grow and not <paramref name="reuse"/>); none when the uploader
    /// is disposed. The textures of pooled slots whose copies finished are let go once the lock is left.
    /// </summary>
    private (UploadSlot? Slot, bool Created) Reserve(UploadSlotKind kind, ulong total, bool reuse)
    {
        var targets = _finishedTargets ??= [];
        var sources = _finishedSources ??= [];
        (UploadSlot? Slot, bool Created) taken;

        lock (_gate)
        {
            if (_disposed)
            {
                return (null, false);
            }

            if (kind == UploadSlotKind.Shared)
            {
                taken = TakeSlot();
            }
            else
            {
                taken = TakePooled(kind, total, reuse, targets, sources);
            }

            if (taken.Slot is not null)
            {
                taken.Slot.Busy = true;
            }
        }

        targets.ForEach(target => target.Dispose());
        targets.Clear();
        sources.ForEach(source => Native.ComObject.Release(source));
        sources.Clear();

        return taken;
    }

    /// <summary>
    /// Outside the lock: the busy slot's previous copy finished, its texture let go, its list open and its upload buffer
    /// (or, <paramref name="onGpu"/>, its scratch buffer) of <paramref name="total"/> bytes.
    /// </summary>
    private void Ready(UploadSlot slot, bool created, ulong total, bool onGpu)
    {
        if (!created)
        {
            var fence = _fence!;

            if (slot.Kind != UploadSlotKind.Shared)
            {
                fence = _gameFence!;
            }

            slot.Waiting = true;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();

            if (WaitFor(fence, slot.Fence, slot.Completed))
            {
                TextureUploadProfile.Waited(slot.Kind == UploadSlotKind.Zero, start);
            }

            slot.Waiting = false;
            slot.Finish();
            slot.Allocator.Reset();
            slot.List.Reset(slot.Allocator, null);
        }

        TextureUploadProfile.Mark(TextureUploadProfile.PreviousCopy);

        if (onGpu)
        {
            EnsureScratch(slot, total);
        }
        else
        {
            EnsureStaging(slot, total);
        }

        TextureUploadProfile.Mark(TextureUploadProfile.Staging);
    }

    /// <summary>The slot's scratch buffer in video memory, grown to <paramref name="size"/> bytes (the GPU detile's rows).</summary>
    private void EnsureScratch(UploadSlot slot, ulong size)
    {
        if (size <= slot.ScratchSize)
        {
            return;
        }

        slot.Scratch?.Dispose();
        slot.Scratch = null;
        slot.ScratchSize = 0;
        var description = Vortice.Direct3D12.ResourceDescription.Buffer(size, ResourceFlags.AllowUnorderedAccess);
        slot.Scratch = _device!.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None, description, ResourceStates.Common);
        slot.ScratchSize = size;
    }

    /// <summary>
    /// Under the lock: a reserved slot no fill used goes back, or is dropped for a new one. With <paramref name="again"/>
    /// (a new pooled slot the desktop refused its upload buffer) its pool makes no more slots; true when it has others.
    /// </summary>
    private bool Unreserve(UploadSlot slot, bool drop, bool again)
    {
        lock (_gate)
        {
            slot.Busy = false;
            slot.Waiting = false;

            if (drop)
            {
                Drop(slot);
            }

            Monitor.PulseAll(_gate);

            if (!again)
            {
                return false;
            }

            var pool = Pool(slot.Kind);
            pool.Freeze();

            return pool.Count > 0;
        }
    }

    /// <summary>The pool of the game threads' slots or of the zero fills'.</summary>
    private UploadSlotPool Pool(UploadSlotKind kind)
    {
        if (kind == UploadSlotKind.Zero)
        {
            return _zeroPool;
        }

        return _gamePool;
    }

    /// <summary>The slots there are, of the shared ring and of both pools.</summary>
    private IEnumerable<UploadSlot> AllSlots()
    {
        return _slots.OfType<UploadSlot>().Concat(_gamePool.Slots).Concat(_zeroPool.Slots);
    }

    /// <summary>
    /// Under the lock: submits the filled slot's copy, unless the uploader was disposed meanwhile. The slot's fence value
    /// is set before the Signal: if the Signal fails, the next upload signals the same value after this one on the same
    /// queue, so the slot is never reused before its copy ran.
    /// </summary>
    private bool Finish(Fill fill, GpuTexture texture)
    {
        lock (_gate)
        {
            var slot = fill.Slot;

            try
            {
                if (_disposed)
                {
                    fill.Resource.Dispose();

                    return false;
                }

                slot.Target = fill.Resource;

                // The two queues are not ordered otherwise: a copy waits for the texture's last copy on the other one.
                if (slot.Kind != UploadSlotKind.Shared)
                {
                    After(_gameQueue!, _fence!, Volatile.Read(ref texture.SharedCopy));
                    Volatile.Write(ref texture.GameCopy, Submit(_gameQueue!, _gameFence!, slot, ref _gameSubmitted, DebugLayer.GpuTimings.GameUploadQueue));

                    return true;
                }

                After(_queue!, _gameFence!, Volatile.Read(ref texture.GameCopy));
                Volatile.Write(ref texture.SharedCopy, Submit(_queue!, _fence!, slot, ref _submitted, DebugLayer.GpuTimings.UploadQueue));

                return true;
            }
            catch (Exception exception) when (Expected(exception))
            {
                _failure = exception.Message;

                return false;
            }
            finally
            {
                slot.Busy = false;
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    /// Under the lock: runs the slot's list on <paramref name="queue"/> and signals the next value of <paramref name="fence"/>,
    /// which is returned (the slot's value is the caller's to set before anything can fail: see <see cref="Finish"/>).
    /// </summary>
    private static ulong Submit(ID3D12CommandQueue queue, ID3D12Fence fence, UploadSlot slot, ref ulong submitted, int number)
    {
        ulong value = submitted + 1;
        slot.Fence = value;
        queue.ExecuteCommandList(slot.List);
        queue.Signal(fence, value).CheckError();

        DebugLayer.GpuTimings.OwnExecuted(number, queue.NativePointer, fence.NativePointer, value, slot.List.NativePointer);
        Volatile.Write(ref submitted, value);

        return value;
    }

    /// <summary>Has <paramref name="queue"/> wait on the GPU for <paramref name="fence"/> to reach <paramref name="value"/>, unless it has.</summary>
    private static void After(ID3D12CommandQueue queue, ID3D12Fence fence, ulong value)
    {
        if (value != 0 && fence.CompletedValue < value)
        {
            queue.Wait(fence, value).CheckError();
        }
    }

    /// <summary>After a failed detile or record: the texture is let go and the slot, whose list is open, dropped for a new one.</summary>
    private void Abandon(Fill fill)
    {
        lock (_gate)
        {
            fill.Resource.Dispose();
            fill.Slot.Busy = false;
            Drop(fill.Slot);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Drops <paramref name="slot"/> (its list open, nothing of it on the GPU); a later fill makes a new one.</summary>
    private void Drop(UploadSlot slot)
    {
        if (slot.Kind != UploadSlotKind.Shared)
        {
            Pool(slot.Kind).Remove(slot);
        }
        else if (ReferenceEquals(_slots[slot.Index], slot))
        {
            _slots[slot.Index] = null;
        }

        Interlocked.Add(ref _stagingBytes, -(long)slot.Size);
        slot.Size = 0;
        slot.Dispose();
    }

    /// <summary>The subresources one fill copies, their footprints laid out; 0 when the texture cannot be filled.</summary>
    private int Subresources(GpuTexture texture, ID3D12Resource resource, Footprints layout, out ulong total)
    {
        var description = resource.Description;
        int count = description.MipLevels;
        total = 0;

        if (description.Dimension != ResourceDimension.Texture3D)
        {
            count *= description.DepthOrArraySize;
        }

        if (count > MaxSubresources || count > texture.Layout.Planes[0].MipCount * texture.Layout.Planes[0].Slices)
        {
            return 0;
        }

        _device!.GetCopyableFootprints(description, 0, (uint)count, 0, layout.Placed, layout.Rows, layout.RowSizes, out total);

        if (!Fits(texture, count, layout))
        {
            return 0;
        }

        return count;
    }

    /// <summary>Under the lock: the device, queue and fence made the first time; false when the uploader is disposed.</summary>
    private bool Opened(nint device)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_device is null)
            {
                Marshal.AddRef(device);
                _device = new ID3D12Device(device);
            }

            // The game threads' fills on a queue of their own, at high priority: on the shared queue they waited for the
            // refresh worker's copies before them (a game thread's waits for its slot's previous copy: 30 s in one load).
            _queue ??= _device.CreateCommandQueue(new Vortice.Direct3D12.CommandQueueDescription(CommandListType.Direct));
            _fence ??= _device.CreateFence(0);
            _gameQueue ??= _device.CreateCommandQueue(new Vortice.Direct3D12.CommandQueueDescription(CommandListType.Direct, CommandQueuePriority.High));
            _gameFence ??= _device.CreateFence(0);

            return true;
        }
    }

    /// <summary>
    /// Under the lock: the next slot once no fill holds it (a new one, its list open, when there is none), and whether it
    /// is new; the next fill takes the slot after it. The slot's previous copy may still run (<see cref="Ready"/>).
    /// </summary>
    private (UploadSlot? Slot, bool Created) TakeSlot()
    {
        int index = _next;
        _next = (index + 1) % Slots;

        // Another thread may still be filling this slot (detiling outside the lock): its copy is submitted first.
        while (_slots[index]?.Busy == true)
        {
            Monitor.Wait(_gate);
        }

        if (_disposed)
        {
            return (null, false);
        }

        var slot = _slots[index];
        bool created = slot is null;

        if (slot is null)
        {
            slot = new UploadSlot(_device!, UploadSlotKind.Shared, index);
            _slots[index] = slot;
        }

        return (slot, created);
    }

    /// <summary>
    /// Under the lock: a slot of the pool of <paramref name="kind"/> for a fill of <paramref name="total"/> bytes
    /// (<see cref="UploadSlotPool.Take"/>), a new one when the pool may grow, and whether it is new; none when the
    /// uploader was disposed meanwhile. While other fills hold every slot it waits for one to be submitted.
    /// </summary>
    private (UploadSlot? Slot, bool Created) TakePooled(UploadSlotKind kind, ulong total, bool reuse, List<ID3D12Resource> targets, List<nint> sources)
    {
        var pool = Pool(kind);
        var slot = pool.Take(_gameFence!.CompletedValue, total, reuse, targets, sources, out bool make);

        while (slot is null && !make)
        {
            Monitor.Wait(_gate);

            if (_disposed)
            {
                return (null, false);
            }

            slot = pool.Take(_gameFence!.CompletedValue, total, reuse, targets, sources, out make);
        }

        if (slot is not null)
        {
            return (slot, false);
        }

        slot = new UploadSlot(_device!, kind, 0);
        pool.Add(slot);

        return (slot, true);
    }

    /// <summary>Waits for <paramref name="fence"/> to reach <paramref name="value"/>; false when it had already.</summary>
    private bool WaitFor(ID3D12Fence fence, ulong value, AutoResetEvent completed)
    {
        if (value == 0 || fence.CompletedValue >= value)
        {
            return false;
        }

        fence.SetEventOnCompletion(value, completed.SafeWaitHandle.DangerousGetHandle()).CheckError();

        for (int waited = 0; fence.CompletedValue < value; waited++)
        {
            if (_device!.DeviceRemovedReason.Failure)
            {
                Diagnostics.DeviceLoss.Noticed("a texture upload found the device removed");

                throw new InvalidOperationException($"device removed: {_device.DeviceRemovedReason}");
            }

            if (waited > MaxWaits)
            {
                throw new TimeoutException("the GPU did not finish a texture upload");
            }

            completed.WaitOne(WaitMilliseconds);
        }

        return true;
    }

    private bool TryWaitFor(ID3D12Fence? fence, ulong value)
    {
        if (fence is null)
        {
            return true;
        }

        try
        {
            _ = WaitFor(fence, value, _completed);

            return true;
        }
        catch (Exception exception) when (exception is SharpGen.Runtime.SharpGenException or InvalidOperationException or TimeoutException)
        {
            return false;
        }
    }

    private void EnsureStaging(UploadSlot slot, ulong size)
    {
        // A slot keeps its upload buffer, write-combined memory, for the next fill; one a large texture grew past
        // LargeStaging goes back once a fill that fits in less takes the slot (16 slots each kept their largest).
        bool shrink = slot.Size > LargeStaging && size <= LargeStaging;

        if (size <= slot.Size && !shrink)
        {
            return;
        }

        Interlocked.Add(ref _stagingBytes, -(long)slot.Size);

        // A failed creation or Map leaves no upload buffer, never the disposed one.
        slot.Staging?.Dispose();
        slot.Staging = null;
        slot.Data = null;
        slot.Size = 0;

        var staging = CreateStaging(_device!, size);
        slot.Staging = staging;
        void* data;
        staging.Map(0, null, &data).CheckError();
        slot.Data = (byte*)data;
        slot.Size = size;

        long held = Interlocked.Add(ref _stagingBytes, (long)size);
        long peak = Interlocked.Read(ref _stagingPeak);

        while (held > peak)
        {
            long seen = Interlocked.CompareExchange(ref _stagingPeak, held, peak);

            if (seen == peak)
            {
                break;
            }

            peak = seen;
        }
    }

    /// <summary>The bytes of the upload buffers the slots keep (write-combined system memory).</summary>
    public long StagingBytes => Interlocked.Read(ref _stagingBytes);

    /// <summary>The most bytes the slots' upload buffers held at once.</summary>
    public long StagingPeakBytes => Interlocked.Read(ref _stagingPeak);

    /// <summary>The upload buffers' bytes past which the game threads' fills make no more slots (<see cref="GamePoolBytes"/>; tests lower it).</summary>
    internal ulong GamePoolByteCap
    {
        get => _gamePool.ByteCap;
        set => _gamePool.ByteCap = value;
    }

    /// <summary>The game threads' slots there are.</summary>
    internal int GamePoolSlots
    {
        get
        {
            lock (_gate)
            {
                return _gamePool.Count;
            }
        }
    }

    /// <summary>The slots that hold a texture: their last copy's, until a fill finds the copy finished.</summary>
    internal int HeldTextures
    {
        get
        {
            lock (_gate)
            {
                return AllSlots().Count(slot => slot.Target is not null);
            }
        }
    }

    /// <summary>
    /// The sample line's fragment: the upload buffers' bytes now and at their peak, and the pools of the game threads'
    /// and the zero fills' slots with the fills that had to wait for a copy at a cap.
    /// </summary>
    public string Summary()
    {
        const int MebibyteShift = 20;

        lock (_gate)
        {
            string game = $"game threads' slots {_gamePool.Count} (most {_gamePool.Peak}, {_gamePool.Bytes >> MebibyteShift} MiB of {_gamePool.ByteCap >> MebibyteShift}, {_gamePool.CapWaits} fills waited at the cap)";
            string zero = $"zero fills' slots {_zeroPool.Count} (most {_zeroPool.Peak} of {MaxZeroSlots}, {_zeroPool.CapWaits} fills waited at the cap)";

            return $"; upload buffers {StagingBytes >> MebibyteShift} MiB, {StagingPeakBytes >> MebibyteShift} MiB at their peak; {game}; {zero}";
        }
    }

    private static ID3D12Resource UploadBuffer(ID3D12Device device, ulong size)
    {
        return device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(size), ResourceStates.GenericRead);
    }

    /// <summary>Whether every XG mip's rows fit the desktop footprint (element size and block rows agree).</summary>
    private static bool Fits(GpuTexture texture, int count, Footprints layout)
    {
        var tiling = texture.Layout;
        ref readonly var plane = ref tiling.Planes[0];

        for (int subresource = 0; subresource < count; subresource++)
        {
            ref readonly var mip = ref plane.Mips[subresource % plane.MipCount];
            ulong rowBytes = (ulong)mip.WidthElements * (ulong)plane.BytesPerElement;

            if (rowBytes > layout.RowSizes[subresource] || mip.HeightElements > layout.Rows[subresource])
            {
                return false;
            }
        }

        return true;
    }

    private static void Detile(GpuTexture texture, byte* source, byte* staging, int count, bool[]? only, Footprints layout)
    {
        var tiling = texture.Layout;

        for (int subresource = 0; subresource < count; subresource++)
        {
            if (!Takes(only, subresource))
            {
                continue;
            }

            ref readonly var footprint = ref layout.Placed[subresource];
            uint rowPitch = footprint.Footprint.RowPitch;
            uint slicePitch = rowPitch * layout.Rows[subresource];
            XgCopier.From(tiling, staging + footprint.Offset, 0, (uint)subresource, source, rowPitch, slicePitch);
        }
    }

    /// <summary>Whether a fill limited to <paramref name="only"/> (every subresource when null) copies <paramref name="subresource"/>.</summary>
    private static bool Takes(bool[]? only, int subresource)
    {
        return only is null || (subresource < only.Length && only[subresource]);
    }

    /// <summary>
    /// The zeroed buffer in video memory a zero fill copies from, at least as large as the largest of the fill's
    /// <paramref name="count"/> subresources (each copied from its start); null past <see cref="MaxZeroBytes"/>. A committed
    /// buffer is zeroed when made and nothing writes it; one outgrown stays alive for copies still running, until disposal.
    /// </summary>
    private ID3D12Resource? ZeroBuffer(Footprints layout, int count)
    {
        ulong needed = 0;

        for (int subresource = 0; subresource < count; subresource++)
        {
            var footprint = layout.Placed[subresource].Footprint;
            needed = Math.Max(needed, (ulong)footprint.RowPitch * layout.Rows[subresource] * (ulong)footprint.Depth);
        }

        if (needed > MaxZeroBytes)
        {
            return null;
        }

        lock (_gate)
        {
            if (_zeros is null || _zeroBytes < needed)
            {
                if (_zeros is not null)
                {
                    _outgrownZeros.Add(_zeros);
                }

                // Doubling: the outgrown buffers together stay smaller than the one in use.
                ulong size = Math.Max(System.Numerics.BitOperations.RoundUpToPowerOf2(needed), MinZeroBytes);
                _zeros = _device!.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(size), ResourceStates.CopySource);
                _zeroBytes = size;
            }

            return _zeros;
        }
    }

    /// <summary>Copies of the zero buffer into each subresource of the fill, between transitions out of and back into <paramref name="state"/>.</summary>
    private static void RecordZeros(Fill fill, ID3D12Resource zeros, int state, Footprints layout)
    {
        var list = fill.Slot.List;
        DebugLayer.GpuTimings.OwnBegin(list.NativePointer, DebugLayer.GpuTimings.UploadPass);

        var resting = (ResourceStates)state;
        bool transition = state != CopyDestState;

        if (transition)
        {
            list.ResourceBarrierTransition(fill.Resource, resting, ResourceStates.CopyDest);
        }

        for (int subresource = 0; subresource < fill.Count; subresource++)
        {
            var placed = layout.Placed[subresource] with { Offset = 0 };
            list.CopyTextureRegion(new TextureCopyLocation(fill.Resource, (uint)subresource), 0, 0, 0, new TextureCopyLocation(zeros, placed), null);
        }

        if (transition)
        {
            list.ResourceBarrierTransition(fill.Resource, ResourceStates.CopyDest, resting);
        }
    }

    private static void Record(UploadSlot slot, ID3D12Resource resource, int state, int count, bool[]? only, Footprints layout)
    {
        var list = slot.List;
        DebugLayer.GpuTimings.OwnBegin(list.NativePointer, DebugLayer.GpuTimings.UploadPass);

        var resting = (ResourceStates)state;
        bool transition = state != CopyDestState;

        if (transition)
        {
            list.ResourceBarrierTransition(resource, resting, ResourceStates.CopyDest);
        }

        for (int subresource = 0; subresource < count; subresource++)
        {
            if (!Takes(only, subresource))
            {
                continue;
            }

            var source = new TextureCopyLocation(slot.Staging!, layout.Placed[subresource]);
            list.CopyTextureRegion(new TextureCopyLocation(resource, (uint)subresource), 0, 0, 0, source, null);
        }

        if (transition)
        {
            list.ResourceBarrierTransition(resource, ResourceStates.CopyDest, resting);
        }
    }

    /// <summary>
    /// The GPU detile of <paramref name="fill"/>'s one subresource: the scratch buffer into unordered access, a dispatch
    /// per piece of a run (up to <see cref="GpuDetileProgram.MaxGroups"/> groups), then the copy of the scratch's rows
    /// into the texture between transitions as <see cref="Record"/> makes them, and the scratch back to COMMON.
    /// </summary>
    private static void RecordDetile(Fill fill, int state, List<DetileRun> runs, in GpuDetileShape shape, Footprints layout, (nint Root, nint Pipeline) program)
    {
        var slot = fill.Slot;
        var list = slot.List;
        DebugLayer.GpuTimings.OwnBegin(list.NativePointer, DebugLayer.GpuTimings.DetilePass);

        var scratch = slot.Scratch!;
        nint native = list.NativePointer;
        list.ResourceBarrierTransition(scratch, ResourceStates.Common, ResourceStates.UnorderedAccess);
        ((delegate* unmanaged<nint, nint, void>)Native.ComObject.Slot(native, SetComputeRootSignatureSlot))(native, program.Root);

        ((delegate* unmanaged<nint, nint, void>)Native.ComObject.Slot(native, SetPipelineStateSlot))(native, program.Pipeline);
        ((delegate* unmanaged<nint, uint, ulong, void>)Native.ComObject.Slot(native, SetComputeUnorderedAccessSlot))(native, GpuDetileProgram.ScratchParameter, scratch.GPUVirtualAddress);
        uint* constants = stackalloc uint[(int)GpuDetileProgram.Constants];
        shape.Write(constants, layout.Placed[0].Footprint.RowPitch);

        foreach (var run in runs)
        {
            Marshal.AddRef(run.Buffer);
            slot.Sources.Add(run.Buffer);
            DispatchRun(native, run, constants);
        }

        list.ResourceBarrierTransition(scratch, ResourceStates.UnorderedAccess, ResourceStates.CopySource);
        var resting = (ResourceStates)state;
        bool transition = state != CopyDestState;

        if (transition)
        {
            list.ResourceBarrierTransition(fill.Resource, resting, ResourceStates.CopyDest);
        }

        list.CopyTextureRegion(new TextureCopyLocation(fill.Resource, 0), 0, 0, 0, new TextureCopyLocation(scratch, layout.Placed[0]), null);

        if (transition)
        {
            list.ResourceBarrierTransition(fill.Resource, ResourceStates.CopyDest, resting);
        }

        list.ResourceBarrierTransition(scratch, ResourceStates.CopySource, ResourceStates.Common);
    }

    /// <summary>The dispatches of one run, in pieces of at most <see cref="GpuDetileProgram.MaxGroups"/> groups.</summary>
    private static void DispatchRun(nint list, DetileRun run, uint* constants)
    {
        ulong address = Binding.DesktopCalls.GpuAddress(run.Buffer) + run.Offset;
        ulong dwords = run.Bytes / DwordBytes;
        ulong pieceDwords = (ulong)GpuDetileProgram.MaxGroups * GpuDetileProgram.GroupThreads;
        var view = (delegate* unmanaged<nint, uint, ulong, void>)Native.ComObject.Slot(list, SetComputeShaderResourceSlot);
        var set = (delegate* unmanaged<nint, uint, uint, uint*, uint, void>)Native.ComObject.Slot(list, SetComputeConstantsSlot);
        var dispatch = (delegate* unmanaged<nint, uint, uint, uint, void>)Native.ComObject.Slot(list, DispatchSlot);

        for (ulong done = 0; done < dwords; done += pieceDwords)
        {
            uint piece = (uint)Math.Min(pieceDwords, dwords - done);
            constants[GpuDetileProgram.StartConstant] = (uint)(run.Start + (done * DwordBytes));
            constants[GpuDetileProgram.DwordsConstant] = piece;
            view(list, GpuDetileProgram.RunParameter, address + (done * DwordBytes));
            set(list, GpuDetileProgram.ConstantsParameter, GpuDetileProgram.Constants, constants, 0);
            dispatch(list, (piece + GpuDetileProgram.GroupThreads - 1) / GpuDetileProgram.GroupThreads, 1, 1);
        }
    }

    /// <summary>One fill's copyable footprints, rows and row sizes per subresource (a thread's, reused).</summary>
    private sealed class Footprints
    {
        public PlacedSubresourceFootPrint[] Placed { get; } = new PlacedSubresourceFootPrint[MaxSubresources];

        public uint[] Rows { get; } = new uint[MaxSubresources];

        public ulong[] RowSizes { get; } = new ulong[MaxSubresources];
    }

    /// <summary>A fill between its slot taken and its copy submitted: the slot, the texture's reference, its subresources.</summary>
    private sealed record Fill(UploadSlot Slot, ID3D12Resource Resource, int Count);
}
