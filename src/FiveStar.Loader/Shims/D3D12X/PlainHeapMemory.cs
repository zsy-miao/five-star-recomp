// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Resources;
using Vortice.Direct3D12;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// <c>--plain-video-pages</c> (<see cref="XMemPlainPages"/>): the default heaps game ranges have as their GPU home, and
/// the copies between a heap page and the section page of the frame mapped there. A copy is a GPU copy between two
/// buffers placed for it, on a queue of its own, and the caller waits for it; one back to the section first waits for
/// the work the game's queues have submitted, which may still write the page. Without the heap's size plus
/// <see cref="LocalHeadroom"/> left in the GPU's local budget there is no heap and the range stays system memory.
/// </summary>
internal sealed class PlainHeapMemory : IDisposable
{
    /// <summary>Local video memory left to everything else when a heap is made.</summary>
    private const ulong LocalHeadroom = 1UL << 30;

    /// <summary>The heap's alignment (D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT).</summary>
    private const ulong Alignment = 0x10000;

    /// <summary>D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, and with ALLOW_CROSS_ADAPTER, which a buffer on a section heap needs.</summary>
    private const int UnorderedAccess = 0x4;
    private const int SectionBufferFlags = 0x14;

    private const int CommonState = 0;
    private const int WaitMilliseconds = 10_000;
    private const int MebibyteShift = 20;

    private readonly object _gate = new();
    private readonly Func<nint> _native;
    private readonly SectionHeaps _sections;
    private readonly LoaderLog _log;
    private readonly List<ID3D12Heap> _heaps = [];
    private readonly ManualResetEvent _completed = new(false);
    private ID3D12Device? _device;
    private ID3D12CommandQueue? _queue;
    private ID3D12CommandAllocator? _allocator;
    private ID3D12GraphicsCommandList? _list;
    private ID3D12Fence? _fence;
    private ulong _value;
    private long _bytes;

    /// <param name="device">Gives the desktop device, making it when the game has not yet; 0 when there is none.</param>
    /// <param name="sections">The heaps over the page sections, the other side of every copy.</param>
    /// <param name="log">The loader log.</param>
    public PlainHeapMemory(Func<nint> device, SectionHeaps sections, LoaderLog log)
    {
        _native = device;
        _sections = sections;
        _log = log;
    }

    /// <summary>Bytes of game ranges with a default heap.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>Whether a heap of so many bytes fits the GPU's local memory; null for the budget's answer. Replaced in tests.</summary>
    public Func<ulong, bool>? Room { get; set; }

    /// <summary>Whether the device's adapter has unified memory (<see cref="AdapterMemory"/>): no plain home applies there. Replaced in tests.</summary>
    public Func<nint, bool> Unified { get; set; } = AdapterMemory.Unified;

    public void Dispose()
    {
        _completed.Dispose();
    }

    /// <summary>A default heap of <paramref name="bytes"/> for buffers, zeroed; 0, with a warning saying why, when there is none.</summary>
    public nint Create(ulong bytes)
    {
        lock (_gate)
        {
            if (!Open() || OnUnifiedMemory() || !Fits(bytes))
            {
                return 0;
            }

            try
            {
                var description = new HeapDescription { SizeInBytes = bytes, Properties = new Vortice.Direct3D12.HeapProperties(HeapType.Default), Alignment = Alignment, Flags = HeapFlags.AllowOnlyBuffers };
                var heap = _device!.CreateHeap<ID3D12Heap>(description);
                _heaps.Add(heap);
                Interlocked.Add(ref _bytes, (long)bytes);

                return heap.NativePointer;
            }
            catch (SharpGen.Runtime.SharpGenException exception)
            {
                _log.Warn($"[d3d12_xs] --plain-video-pages: no default heap of {bytes >> MebibyteShift} MiB ({exception.Message}): system memory instead");

                return 0;
            }
        }
    }

    /// <summary>Runs <paramref name="copy"/> on the GPU and waits for it; false when a buffer, the copy or the wait failed.</summary>
    public bool Copy(XMemPlainCopy copy)
    {
        lock (_gate)
        {
            if (!Open())
            {
                return false;
            }

            nint native = _device!.NativePointer;
            nint sectionHeap = _sections.Heap(native, copy.Section, copy.SectionOffset, SectionHeapUse.Placed, out ulong inHeap, out _);

            if (sectionHeap == 0)
            {
                return false;
            }

            nint section = Binding.DesktopCalls.CreatePlacedBuffer(native, sectionHeap, inHeap, XMemPhysicalMemory.PageSize, SectionBufferFlags, CommonState);
            nint plain = Binding.DesktopCalls.CreatePlacedBuffer(native, copy.Heap, copy.HeapOffset, XMemPhysicalMemory.PageSize, UnorderedAccess, CommonState);

            return Run(copy, section, plain);
        }
    }

    /// <summary>The copy between the two placed buffers, which are released after it; under the gate.</summary>
    private bool Run(XMemPlainCopy copy, nint section, nint plain)
    {
        if (section == 0 || plain == 0)
        {
            ComObject.Release(section);
            ComObject.Release(plain);

            return false;
        }

        using var sectionBuffer = new ID3D12Resource(section);
        using var plainBuffer = new ID3D12Resource(plain);

        try
        {
            _allocator!.Reset();
            _list!.Reset(_allocator, null);

            if (copy.Back)
            {
                WaitForQueues();
                _list.CopyBufferRegion(sectionBuffer, copy.InPage, plainBuffer, copy.InPage, copy.Bytes);
            }
            else
            {
                _list.CopyBufferRegion(plainBuffer, copy.InPage, sectionBuffer, copy.InPage, copy.Bytes);
            }

            _list.Close();
            _queue!.ExecuteCommandList(_list);
            _queue.Signal(_fence, ++_value).CheckError();
            _completed.Reset();
            _fence!.SetEventOnCompletion(_value, _completed.SafeWaitHandle.DangerousGetHandle()).CheckError();

            return _completed.WaitOne(WaitMilliseconds);
        }
        catch (SharpGen.Runtime.SharpGenException exception)
        {
            _log.Warn($"[d3d12_xs] --plain-video-pages: a page copy failed: {exception.Message}");

            return false;
        }
    }

    /// <summary>Waits, at most <see cref="WaitMilliseconds"/>, until the game's queues have finished what they were given: work that may still write the page.</summary>
    private static void WaitForQueues()
    {
        ulong[] marks = QueueProgress.Submitted();
        var waited = System.Diagnostics.Stopwatch.StartNew();

        while (!GpuTextureRegistry.Finished(marks, QueueProgress.Completed()) && waited.ElapsedMilliseconds < WaitMilliseconds)
        {
            Thread.Sleep(1);
        }
    }

    /// <summary>Whether the adapter has unified memory, where the range is the GPU's own memory already and stays in place (logged).</summary>
    private bool OnUnifiedMemory()
    {
        if (!Unified(_device!.NativePointer))
        {
            return false;
        }

        _log.Info("  [d3d12_xs] --plain-video-pages: the adapter has unified memory, which the GPU reads as its own: the range stays system memory in place");

        return true;
    }

    /// <summary>Whether the GPU's local budget has <paramref name="bytes"/> and <see cref="LocalHeadroom"/> left; true when it cannot be read.</summary>
    private bool Fits(ulong bytes)
    {
        bool fits = true;

        if (Room is not null)
        {
            fits = Room(bytes);
        }
        else
        {
            using var budget = GpuMemoryBudget.Open(_device!.NativePointer, _log);

            if (budget is not null && budget.TryReadLocal(out ulong total, out ulong usage))
            {
                fits = usage + bytes + LocalHeadroom <= total;
            }
        }

        if (!fits)
        {
            _log.Warn($"[d3d12_xs] --plain-video-pages: a default heap of {bytes >> MebibyteShift} MiB does not fit the GPU's local budget with 1 GiB to spare: system memory instead");
        }

        return fits;
    }

    /// <summary>The device and the queue the copies run on, made at the first call; false, warned once, without a device.</summary>
    private bool Open()
    {
        if (_queue is not null)
        {
            return true;
        }

        nint native = _native();

        if (native == 0)
        {
            _log.Warn("[d3d12_xs] --plain-video-pages: no device: system memory instead");

            return false;
        }

        try
        {
            Marshal.AddRef(native);
            _device = new ID3D12Device(native);
            _allocator = _device.CreateCommandAllocator(CommandListType.Direct);
            _list = _device.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, _allocator, null);
            _list.Close();

            _fence = _device.CreateFence(0);
            _queue = _device.CreateCommandQueue(new Vortice.Direct3D12.CommandQueueDescription(CommandListType.Direct));

            return true;
        }
        catch (SharpGen.Runtime.SharpGenException exception)
        {
            _log.Warn($"[d3d12_xs] --plain-video-pages: no queue for the page copies: {exception.Message}");

            return false;
        }
    }
}
