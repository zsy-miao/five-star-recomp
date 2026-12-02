// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.DebugLayer;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Command-list slot 15, CopyBufferRegion (desktop slot 15). A buffer at a console address (slot 133) may be a run of
/// pages or share the desktop buffer over the game's own memory with other resources (<see cref="XboxPlacedResources"/>),
/// so its offsets are console ones: each side becomes the desktop buffer holding its console address, with the offset
/// moved there (ExecuteIndirect's argument and count buffers too). Any other resource passes unwrapped.
/// </summary>
internal static unsafe class BufferCopies
{
    public const int CopyBufferRegionSlot = 15;

    private const int DesktopCopyBufferRegion = 15;

    [HotPath]
    [UnmanagedCallersOnly]
    public static void CopyBufferRegion(XboxObject* self, nint destination, ulong destinationOffset, nint source, ulong sourceOffset, ulong bytes)
    {
        try
        {
            ListSegments.Of(self)->Commands++;
            IndirectGather.Wrote(self, IndirectGatherMiss.AfterCopy);
            DebugLayer.GpuTimings.Copy((nint)self, self->Inner);
            Memory.MemoryCensus.Gpu(GameAddress(destination, destinationOffset), bytes, write: true);
            Resources.TextureConversion.GpuWrote(GameAddress(destination, destinationOffset), bytes);
            Memory.MemoryCensus.Gpu(GameAddress(source, sourceOffset), bytes, write: false);

            if (CopyReads.Enabled)
            {
                CopyReads.Copied((nint)self, GameAddress(destination, destinationOffset), bytes);
            }

            nint desktopDestination = Desktop(destination, ref destinationOffset);
            nint desktopSource = Desktop(source, ref sourceOffset);
            GpuBreadcrumbs.Before(self, RecordedCommand.CopyBuffer);
            BarHeapMemory.Copy("CopyBufferRegion", desktopDestination, destinationOffset, desktopSource, sourceOffset, bytes);

            if (NullAddressCheck.DropsCopy(self, desktopDestination, destinationOffset, desktopSource, sourceOffset, bytes))
            {
                return;
            }

            nint inner = self->Inner;
            var copy = (delegate* unmanaged<nint, nint, ulong, nint, ulong, ulong, void>)ComObject.Slot(inner, DesktopCopyBufferRegion);
            copy(inner, desktopDestination, destinationOffset, desktopSource, sourceOffset, bytes);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "BufferCopies.CopyBufferRegion");
        }
    }

    /// <summary>The console address of <paramref name="wrapper"/>'s byte at <paramref name="offset"/>; 0 for a resource not at one.</summary>
    [HotPath]
    internal static ulong GameAddress(nint wrapper, ulong offset)
    {
        var resource = ShimContext.Runtime.D3D12X.Objects.AsResource(wrapper);

        if (resource == null || resource->GameAddress == 0 || resource->Dimension != ResourceDescription.BufferDimension)
        {
            return 0;
        }

        return resource->GameAddress + offset;
    }

    /// <summary>The desktop buffer holding <paramref name="wrapper"/>'s byte at <paramref name="offset"/>, the offset moved to it.</summary>
    [HotPath]
    internal static nint Desktop(nint wrapper, ref ulong offset)
    {
        var d3d12x = ShimContext.Runtime.D3D12X;
        var resource = d3d12x.Objects.AsResource(wrapper);

        if (resource == null || resource->GameAddress == 0 || resource->Dimension != ResourceDescription.BufferDimension)
        {
            return d3d12x.Objects.Unwrap(wrapper);
        }

        ulong address = resource->GameAddress + offset;

        if (!d3d12x.GameMemory.TryFind(address, out var range) || range.Resource == 0)
        {
            return d3d12x.Objects.Unwrap(wrapper);
        }

        offset = address - range.GameAddress;

        return range.Resource;
    }
}
