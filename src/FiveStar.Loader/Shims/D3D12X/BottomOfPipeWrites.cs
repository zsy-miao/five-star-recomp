// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.DebugLayer;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Command-list slots 71 and 72 (X-only), Write32BitValueBottomOfPipeX and Write64BitValueBottomOfPipeX
/// (address, value, flush, flags): values the GPU writes to game memory once the list's earlier work is done. Each
/// becomes desktop WriteBufferImmediate in MARKER_OUT mode at the desktop address the address table gives
/// (<see cref="XboxGameMemoryBuffers"/>); an address outside known memory is skipped, warned once.
/// <list type="bullet">
/// <item>71 (address, dword, 0, 0): one dword, a per-frame marker array (0x144ed46a3; 18 dwords a frame from 0x1475DF268).</item>
/// <item>72 (address, 0, 0, 1): flags 1 or 2 ask for the GPU timestamp instead of the value, here a timestamp query's
/// result (0x142482b31, record type 2); written as the console's 100 MHz clock from the CPU's clock when the list is
/// recorded.</item>
/// </list>
/// Slot 74 is a wait, not a write (<see cref="MemoryWaits"/>).
/// </summary>
internal static unsafe class BottomOfPipeWrites
{
    public const int MarkerSlot = 71;
    public const int Write64Slot = 72;

    /// <summary>The bottom-of-pipe timestamp flags of Write64BitValueBottomOfPipeX.</summary>
    private const uint TimestampFlags = 0x3;

    /// <summary>ID3D12GraphicsCommandList2::WriteBufferImmediate and D3D12_WRITEBUFFERIMMEDIATE_MODE_MARKER_OUT (d3d12.h).</summary>
    private const int WriteBufferImmediateSlot = 66;
    private const int MarkerOut = 2;

    /// <summary>The console GPU's timestamp frequency.</summary>
    private const long ConsoleTicksPerSecond = GpuTimestamps.ConsoleTicksPerSecond;

    private const int DwordShift = 32;
    private const int QwordDwords = 2;

    private static long _written;
    private static long _unknownAddress;
    private static long _dropped;
    private static long _cpuTimestamps;

    /// <summary>Writes recorded as the GPU's (each call of slot 71 or 72 that reached the desktop list).</summary>
    public static long Written => Interlocked.Read(ref _written);

    /// <summary>Writes skipped because the address is outside known game memory: a wait on that cell never holds.</summary>
    public static long UnknownAddress => Interlocked.Read(ref _unknownAddress);

    /// <summary>Writes skipped by the null-address check (<see cref="NullAddressCheck"/>).</summary>
    public static long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>
    /// Timestamps (slot 72 with flags 1 or 2) taken from the CPU clock when the list was recorded, not from the GPU
    /// when the work ran: a completion the game can see early.
    /// </summary>
    public static long CpuTimestamps => Interlocked.Read(ref _cpuTimestamps);

    public static void Bind(XboxObjects objects)
    {
        delegate* unmanaged<XboxObject*, ulong, uint, ulong, uint, int> marker = &Marker;
        delegate* unmanaged<XboxObject*, ulong, ulong, ulong, uint, int> write64 = &Value64;
        objects.SetHandler(XboxInterfaceKind.CommandList, MarkerSlot, (nint)marker);
        objects.SetHandler(XboxInterfaceKind.CommandList, Write64Slot, (nint)write64);
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static int Marker(XboxObject* self, ulong address, uint value, ulong flush, uint flags)
    {
        try
        {
            IndirectGather.WroteMemory(self, IndirectGatherMiss.AfterMemoryWrite, address, sizeof(uint));
            MemoryWaitWriters.Wrote(self, address, value, sizeof(uint));
            Write(self, address, &value, 1);

            return HResult.Ok;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "BottomOfPipeWrites.Marker");

            return HResult.Fail;
        }
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static int Value64(XboxObject* self, ulong address, ulong value, ulong flush, uint flags)
    {
        try
        {
            if ((flags & TimestampFlags) != 0)
            {
                // A timestamp query the same list resolves; its value reaches the cell once the GPU ran it (GpuTimestamps).
                if (GpuTimestamps.Record(self, address))
                {
                    IndirectGather.WroteMemory(self, IndirectGatherMiss.AfterMemoryWrite, address, sizeof(ulong));

                    return HResult.Ok;
                }

                value = (ulong)(Stopwatch.GetTimestamp() * (ConsoleTicksPerSecond / (double)Stopwatch.Frequency));
                Interlocked.Increment(ref _cpuTimestamps);
            }

            IndirectGather.WroteMemory(self, IndirectGatherMiss.AfterMemoryWrite, address, sizeof(ulong));
            MemoryWaitWriters.Wrote(self, address, value, sizeof(ulong));
            Write64(self, address, value);

            return HResult.Ok;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "BottomOfPipeWrites.Value64");

            return HResult.Fail;
        }
    }

    [HotPath]
    private static void Write64(XboxObject* self, ulong address, ulong value)
    {
        uint* words = stackalloc uint[] { (uint)value, (uint)(value >> DwordShift) };
        Write(self, address, words, QwordDwords);
    }

    /// <summary><paramref name="count"/> dwords from <paramref name="words"/> to console address <paramref name="address"/>.</summary>
    [HotPath]
    private static void Write(XboxObject* self, ulong address, uint* words, int count)
    {
        Memory.MemoryCensus.Gpu(address, (ulong)count * sizeof(uint), write: true);
        Resources.TextureConversion.GpuWrote(address, (ulong)count * sizeof(uint));
        BarHeapMemory.FrontEndWrite(address);
        var memory = ShimContext.Runtime.D3D12X.GameMemory;
        var parameters = stackalloc WriteParameter[count];

        for (int i = 0; i < count; i++)
        {
            ulong at = address + ((ulong)i * sizeof(uint));

            if (!memory.TryTranslate(at, out ulong desktop))
            {
                Interlocked.Increment(ref _unknownAddress);
                WarnUnknown(at);

                return;
            }

            if (NullAddressCheck.DropsWrite(self, at, desktop))
            {
                Interlocked.Increment(ref _dropped);

                return;
            }

            parameters[i] = new WriteParameter { Address = desktop, Value = words[i] };
        }

        var modes = stackalloc int[count];

        for (int i = 0; i < count; i++)
        {
            modes[i] = MarkerOut;
        }

        Interlocked.Increment(ref _written);
        nint inner = self->Inner;
        ((delegate* unmanaged<nint, uint, WriteParameter*, int*, void>)ComObject.Slot(inner, WriteBufferImmediateSlot))(inner, (uint)count, parameters, modes);
    }

    private static void WarnUnknown(ulong address)
    {
        ShimContext.Runtime.D3D12X.Warnings.Warn("bottom-of-pipe", $"[d3d12_xs] a bottom-of-pipe write to 0x{address:x}, outside known game memory: skipped");
    }

    /// <summary>D3D12_WRITEBUFFERIMMEDIATE_PARAMETER.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct WriteParameter
    {
        public ulong Address;
        public uint Value;
    }
}
