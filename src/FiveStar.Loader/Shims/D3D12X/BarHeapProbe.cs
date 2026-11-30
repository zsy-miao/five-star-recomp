// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using Vortice.Direct3D12;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// <c>FIVESTAR_BAR_PROBE=1</c> in the environment (with <c>--bar-graphics-memory</c>): finds when and for whom GPU writes into the game's GPU upload
/// heap stop working. The driver takes every kind of GPU write into such a heap (copy destination, unordered access,
/// WriteBufferImmediate, query resolve, on direct, compute and copy queues) once it is resident; a heap made not
/// resident lost the device at the probe's first write. On a queue of the loader's own, once a second from the heap's creation, the
/// probe copies <see cref="RecordBytes"/> bytes of the heap's last page back onto themselves (through an upload
/// buffer, so the bytes do not change) and writes one dword there with WriteBufferImmediate; and when the game records
/// a copy into the heap, the probe runs the same copy first (same buffers, offsets and size). Each result is logged
/// with the time and the present, so the log says whether a write of ours fails before the game's does.
/// </summary>
internal sealed unsafe class BarHeapProbe : IDisposable
{
    /// <summary>The size of the record the game's first copy into the heap writes (w813, w489).</summary>
    private const int RecordBytes = 0x44;

    /// <summary>Where the probes write, from the heap's end: the record's place in its page, and a dword after it.</summary>
    private const ulong TailBytes = 0x1000;
    private const ulong RecordOffset = 0xF90;
    private const ulong DwordOffset = 0xFE0;

    private const int SourceBytes = 0x10000;
    private const int WaitMilliseconds = 5000;
    private const int PeriodMilliseconds = 1000;

    /// <summary>Periodic probes logged at first, then every this many.</summary>
    private const long LoggedFirst = 4;
    private const long LoggedEvery = 30;

    /// <summary>Copies of the game's the probe runs first.</summary>
    private const long MimickedCopies = 16;

    /// <summary>ID3D12GraphicsCommandList2::WriteBufferImmediate (d3d12.h); D3D12_WRITEBUFFERIMMEDIATE_MODE_DEFAULT is 0.</summary>
    private const int WriteBufferImmediateSlot = 66;

    private static long _passed;
    private static long _failed;

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly LoaderLog _log;
    private readonly ID3D12Device _device;
    private readonly ID3D12CommandQueue _queue;
    private readonly ID3D12CommandAllocator _allocator;
    private readonly ID3D12GraphicsCommandList2 _list;
    private readonly ID3D12Fence _fence;
    private readonly ID3D12Resource _source;
    private readonly ID3D12Resource _heapBuffer;
    private readonly AutoResetEvent _completed = new(false);
    private readonly byte* _sourceBytes;
    private readonly byte* _mapped;
    private readonly ulong _bytes;
    private ulong _value;
    private long _mimicked;
    private bool _stopped;
    private bool _disposed;

    private BarHeapProbe(nint device, nint heapBuffer, nint mapped, ulong bytes, LoaderLog log)
    {
        _log = log;
        _mapped = (byte*)mapped;
        _bytes = bytes;

        Marshal.AddRef(device);
        Marshal.AddRef(heapBuffer);
        _device = new ID3D12Device(device);
        _heapBuffer = new ID3D12Resource(heapBuffer);

        _queue = _device.CreateCommandQueue(new Vortice.Direct3D12.CommandQueueDescription(CommandListType.Direct));
        _allocator = _device.CreateCommandAllocator(CommandListType.Direct);
        _list = _device.CreateCommandList<ID3D12GraphicsCommandList2>(0, CommandListType.Direct, _allocator, null);
        _list.Close();

        _fence = _device.CreateFence(0);
        _source = _device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None, Vortice.Direct3D12.ResourceDescription.Buffer(SourceBytes), ResourceStates.GenericRead);
        _sourceBytes = Binding.DesktopCalls.Map(_source.NativePointer);
    }

    /// <summary>Whether heaps get a probe (<c>FIVESTAR_BAR_PROBE=1</c>).</summary>
    public static bool Enabled { get; set; } = Environment.GetEnvironmentVariable("FIVESTAR_BAR_PROBE") == "1";

    /// <summary>Probe writes that completed with the device alive, and those that did not.</summary>
    public static long Passed => Interlocked.Read(ref _passed);

    public static long Failed => Interlocked.Read(ref _failed);

    /// <summary>A probe on the heap whose buffer is <paramref name="heapBuffer"/>, its thread started; null when off or it cannot be made.</summary>
    public static BarHeapProbe? Start(nint device, nint heapBuffer, nint mapped, ulong bytes, LoaderLog log)
    {
        if (!Enabled)
        {
            return null;
        }

        try
        {
            var probe = new BarHeapProbe(device, heapBuffer, mapped, bytes, log);
            probe.Periodic(0);
            new Thread(probe.Loop) { IsBackground = true, Name = "fivestar bar probe" }.Start();

            return probe;
        }
        catch (Exception exception) when (exception is SharpGen.Runtime.SharpGenException or InvalidOperationException)
        {
            log.Warn($"[bar probe] not started: {exception.Message}");

            return null;
        }
    }

    /// <summary>
    /// The game records a copy into the heap: the first <see cref="MimickedCopies"/> are run here first, the same
    /// buffers, offsets and size on the probe's queue, and waited for.
    /// </summary>
    public void Mimic(nint destination, ulong destinationOffset, nint source, ulong sourceOffset, ulong bytes)
    {
        if (Interlocked.Increment(ref _mimicked) > MimickedCopies)
        {
            return;
        }

        Marshal.AddRef(source);
        using var from = new ID3D12Resource(source);
        string what = $"the game's copy first: 0x{bytes:x} bytes from 0x{source:x}+0x{sourceOffset:x} to the heap +0x{destinationOffset:x}";
        Run(what, always: true, list => list.CopyBufferRegion(_heapBuffer, destinationOffset, from, sourceOffset, bytes));
    }

    /// <summary>No further probe runs (one under way finishes first), and what the probe made is released.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _stopped = true;
            _disposed = true;
            _source.Dispose();
            _fence.Dispose();
            _list.Dispose();

            _allocator.Dispose();
            _queue.Dispose();
            _heapBuffer.Dispose();
            _device.Dispose();
            _completed.Dispose();
        }
    }

    private void Loop()
    {
        long round = 1;

        while (!_stopped)
        {
            Thread.Sleep(PeriodMilliseconds);
            Periodic(round++);
        }
    }

    /// <summary>One round: the record copied onto itself, then one dword written by the front end.</summary>
    private void Periodic(long round)
    {
        bool logged = round < LoggedFirst || round % LoggedEvery == 0;
        ulong record = _bytes - TailBytes + RecordOffset;
        ulong dword = _bytes - TailBytes + DwordOffset;

        bool copied = Run($"round {round}: copy of 0x{RecordBytes:x} bytes onto the heap +0x{record:x}", logged, list =>
        {
            Buffer.MemoryCopy(_mapped + record, _sourceBytes, RecordBytes, RecordBytes);
            list.CopyBufferRegion(_heapBuffer, record, _source, 0, RecordBytes);
        });

        if (!copied)
        {
            return;
        }

        Run($"round {round}: WriteBufferImmediate onto the heap +0x{dword:x}", logged, list =>
        {
            var parameter = new WriteParameter { Destination = _heapBuffer.GPUVirtualAddress + dword, Value = *(uint*)(_mapped + dword) };
            int mode = 0;
            ((delegate* unmanaged<nint, uint, WriteParameter*, int*, void>)ComObject.Slot(list.NativePointer, WriteBufferImmediateSlot))(list.NativePointer, 1, &parameter, &mode);
        });
    }

    /// <summary>Records with <paramref name="record"/>, runs and waits; false (and no further probe) once one fails.</summary>
    private bool Run(string what, bool always, Action<ID3D12GraphicsCommandList2> record)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return false;
            }

            string outcome = Outcome(record);
            long presents = ShimContext.ActiveRuntime?.D3D12X.Presenter.Presents ?? 0;

            if (outcome.Length == 0)
            {
                Interlocked.Increment(ref _passed);

                if (always)
                {
                    _log.Info($"  [bar probe] {_clock.Elapsed.TotalSeconds:F1} s, present {presents}: {what}: done");
                }

                return true;
            }

            Interlocked.Increment(ref _failed);
            _stopped = true;
            _log.Error($"[bar probe] {_clock.Elapsed.TotalSeconds:F1} s, present {presents}: {what}: {outcome} (after {Passed} probe writes that completed)");

            return false;
        }
    }

    /// <summary>Empty when the list ran to its fence with the device alive; else what went wrong.</summary>
    private string Outcome(Action<ID3D12GraphicsCommandList2> record)
    {
        try
        {
            _allocator.Reset();
            _list.Reset(_allocator, null);
            record(_list);
            _list.Close();

            _queue.ExecuteCommandList(_list);
            _queue.Signal(_fence, ++_value).CheckError();
            _fence.SetEventOnCompletion(_value, _completed.SafeWaitHandle.DangerousGetHandle()).CheckError();

            if (!_completed.WaitOne(WaitMilliseconds))
            {
                return $"NOT DONE after {WaitMilliseconds} ms, device removed reason {HResult.Format(_device.DeviceRemovedReason.Code)}";
            }

            int reason = _device.DeviceRemovedReason.Code;

            if (HResult.Failed(reason))
            {
                return $"device removed, reason {HResult.Format(reason)}";
            }

            return string.Empty;
        }
        catch (SharpGen.Runtime.SharpGenException exception)
        {
            return $"failed: {exception.Message}";
        }
    }

    /// <summary>D3D12_WRITEBUFFERIMMEDIATE_PARAMETER (d3d12.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct WriteParameter
    {
        public ulong Destination;
        public uint Value;
    }
}
