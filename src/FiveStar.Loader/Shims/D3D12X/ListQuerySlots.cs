// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Command-list slots 28, 29 and 30: BeginQuery, EndQuery and ResolveQueryData (desktop 52 to 54). The game wraps the
/// proxy shapes of its occlusion tests in them (0x1432597F0, about twelve a frame) and resolves a frame's queries into
/// a buffer it reads two frames later (0x142484330); its timestamps take list slot 72 instead. Unbound, no result was
/// ever written. The heap is unwrapped and the destination is the desktop buffer over the game's
/// (<see cref="BufferCopies"/>); a type the desktop's occlusion and statistics heaps do not take is dropped.
/// </summary>
internal static unsafe class ListQuerySlots
{
    public const int BeginQuerySlot = 28;
    public const int EndQuerySlot = 29;
    public const int ResolveQueryDataSlot = 30;

    /// <summary>ID3D12GraphicsCommandList::BeginQuery, ::EndQuery and ::ResolveQueryData (d3d12.h).</summary>
    private const int DesktopBeginQuery = 52;
    private const int DesktopEndQuery = 53;
    private const int DesktopResolveQueryData = 54;

    /// <summary>D3D12_QUERY_TYPE_OCCLUSION to D3D12_QUERY_TYPE_PIPELINE_STATISTICS: the types forwarded.</summary>
    private const uint LastDesktopType = 3;

    private static long _dropped;

    /// <summary>Query calls dropped for a type the desktop does not take.</summary>
    public static long Dropped => Interlocked.Read(ref _dropped);

    public static void Register(XboxObjects objects)
    {
        delegate* unmanaged<XboxObject*, nint, uint, uint, void> begin = &BeginQuery;
        delegate* unmanaged<XboxObject*, nint, uint, uint, void> end = &EndQuery;
        delegate* unmanaged<XboxObject*, nint, uint, uint, uint, nint, ulong, void> resolve = &ResolveQueryData;

        objects.SetHandler(XboxInterfaceKind.CommandList, BeginQuerySlot, (nint)begin);
        objects.SetHandler(XboxInterfaceKind.CommandList, EndQuerySlot, (nint)end);
        objects.SetHandler(XboxInterfaceKind.CommandList, ResolveQueryDataSlot, (nint)resolve);
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static void BeginQuery(XboxObject* self, nint heap, uint type, uint index)
    {
        try
        {
            Mark(self, heap, type, index, DesktopBeginQuery);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "ListQuerySlots.BeginQuery");
        }
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static void EndQuery(XboxObject* self, nint heap, uint type, uint index)
    {
        try
        {
            Mark(self, heap, type, index, DesktopEndQuery);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "ListQuerySlots.EndQuery");
        }
    }

    /// <summary>Slot 30: (heap, type, first query, count, destination buffer, offset in it).</summary>
    [HotPath]
    [UnmanagedCallersOnly]
    public static void ResolveQueryData(XboxObject* self, nint heap, uint type, uint first, uint count, nint destination, ulong offset)
    {
        try
        {
            nint desktopHeap = ShimContext.Runtime.D3D12X.Objects.Unwrap(heap);
            Memory.MemoryCensus.Gpu(BufferCopies.GameAddress(destination, offset), (ulong)count * sizeof(ulong), write: true);
            nint buffer = BufferCopies.Desktop(destination, ref offset);
            BarHeapMemory.QueryResolve(buffer);

            if (type > LastDesktopType || desktopHeap == 0 || buffer == 0 || count == 0)
            {
                Interlocked.Increment(ref _dropped);

                return;
            }

            ListSegments.Of(self)->Commands++;
            nint inner = self->Inner;
            var resolve = (delegate* unmanaged<nint, nint, uint, uint, uint, nint, ulong, void>)ComObject.Slot(inner, DesktopResolveQueryData);
            resolve(inner, desktopHeap, type, first, count, buffer, offset);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "ListQuerySlots.ResolveQueryData");
        }
    }

    /// <summary>BeginQuery or EndQuery on the desktop list, with the heap unwrapped.</summary>
    [HotPath]
    private static void Mark(XboxObject* self, nint heap, uint type, uint index, int desktopSlot)
    {
        nint desktopHeap = ShimContext.Runtime.D3D12X.Objects.Unwrap(heap);

        if (type > LastDesktopType || desktopHeap == 0)
        {
            Interlocked.Increment(ref _dropped);

            return;
        }

        ListSegments.Of(self)->Commands++;
        nint inner = self->Inner;
        ((delegate* unmanaged<nint, nint, uint, uint, void>)ComObject.Slot(inner, desktopSlot))(inner, desktopHeap, type, index);
    }
}
