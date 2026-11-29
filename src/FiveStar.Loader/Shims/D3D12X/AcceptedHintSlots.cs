// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Slots the game calls every frame that the desktop has nothing to do for, accepted here so they no longer count as
/// unbound; a value that would change the picture is warned about once and is still not honoured.
/// <list type="bullet">
/// <item>List 75 (one byte from the pipeline, 0x14003281a): whether the pixel shader's own depth-test order is forced.
/// The desktop takes the order from the shader; the results are the same, only the cost differs.</item>
/// <item>List 101 ((2, 1) and (2, 0) around three or more clears, 0x1450a6651): a hint to the console driver.</item>
/// <item>List 126 (a shading rate and two combiners, 0x140032638): every call seen asks for rate 0, one sample per
/// pixel, which is what the desktop draws without it. Another rate is warned about and still not set.</item>
/// <item>List 142 (a 64-bit sample mask for a pixel quad, 16 bits a pixel, 0x1400329e3): mostly all ones, but the game
/// also masks whole pixels of the quad (0xffff000000000000, 0x0000ffff00000000 and four more seen), a
/// stipple the desktop has no state for. Such a mask is warned about and not set: those draws cover every pixel.</item>
/// <item>Allocator 9 (a callback and its context, 0x140188501): the console driver asks the game for command memory
/// through it (0x14555DF10). The desktop allocator owns its memory and never calls it.</item>
/// </list>
/// </summary>
internal static unsafe class AcceptedHintSlots
{
    public const int ForceDepthOrderSlot = 75;
    public const int DriverHintSlot = 101;
    public const int ShadingRateSlot = 126;
    public const int QuadSampleMaskSlot = 142;
    public const int AllocatorCallbackSlot = 9;

    public static void Register(XboxObjects objects)
    {
        delegate* unmanaged<XboxObject*, int, void> order = &ForceDepthOrder;
        delegate* unmanaged<XboxObject*, uint, uint, void> hint = &DriverHint;
        delegate* unmanaged<XboxObject*, uint, void*, void> rate = &ShadingRate;
        delegate* unmanaged<XboxObject*, ulong, void> mask = &QuadSampleMask;
        delegate* unmanaged<XboxObject*, nint, nint, void> callback = &AllocatorCallback;

        objects.SetHandler(XboxInterfaceKind.CommandList, ForceDepthOrderSlot, (nint)order);
        objects.SetHandler(XboxInterfaceKind.CommandList, DriverHintSlot, (nint)hint);
        objects.SetHandler(XboxInterfaceKind.CommandList, ShadingRateSlot, (nint)rate);
        objects.SetHandler(XboxInterfaceKind.CommandList, QuadSampleMaskSlot, (nint)mask);
        objects.SetHandler(XboxInterfaceKind.CommandAllocator, AllocatorCallbackSlot, (nint)callback);
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static void ForceDepthOrder(XboxObject* self, int force)
    {
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static void DriverHint(XboxObject* self, uint hint, uint value)
    {
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static void ShadingRate(XboxObject* self, uint rate, void* combiners)
    {
        try
        {
            if (rate != 0)
            {
                Unhonoured("a shading rate", rate);
            }
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "AcceptedHintSlots.ShadingRate");
        }
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static void QuadSampleMask(XboxObject* self, ulong mask)
    {
        try
        {
            QuadSampleMasks.Set(self, mask);

            if (mask != ulong.MaxValue)
            {
                Unhonoured("a quad sample mask", mask);
            }
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "AcceptedHintSlots.QuadSampleMask");
        }
    }

    [HotPath]
    [UnmanagedCallersOnly]
    public static void AllocatorCallback(XboxObject* self, nint callback, nint context)
    {
    }

    /// <summary>A value the desktop list is not given: warned once per kind and value.</summary>
    private static void Unhonoured(string what, ulong value)
    {
        ShimContext.Runtime.D3D12X.Warnings.Warn($"hint-{what}-{value}", $"[d3d12_xs] {what} of 0x{value:x} is not set on the desktop list (first with this value)");
    }
}
