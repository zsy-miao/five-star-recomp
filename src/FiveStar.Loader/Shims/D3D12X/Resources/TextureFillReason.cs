// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>Why a texture is polled (its pages checked at its views, as without <c>--texture-convert-once</c>) rather than converted once.</summary>
internal enum TextureFillReason
{
    /// <summary>Converted once: refreshed only when a write is reported or guarded.</summary>
    Converted,

    /// <summary>Convert-once is off (<c>--no-texture-convert-once</c>).</summary>
    Off,

    /// <summary>The GPU writes the texture (render target, depth, UAV) or copied into it: never filled from memory.</summary>
    GpuTexture,

    /// <summary>Not in XMem pages: the game's own commits are imported in place, and VirtualProtect is refused there.</summary>
    NotXMem,

    /// <summary>A page of it could not be guarded (outside the guarded range, or VirtualProtect refused).</summary>
    Unguarded,

    /// <summary>A GPU write the command lists name (a copy, a UAV, a bottom-of-pipe write) reaches its memory.</summary>
    GpuWrite,

    /// <summary>The self-check found bytes that changed twice with no write reported or guarded.</summary>
    SelfCheck,

    /// <summary>A file read writes into its pages: the kernel's write would fail on a guard, so the guard is taken off.</summary>
    KernelWrite,

    /// <summary>The CPU writes a page of it again and again (data sharing the page): guarding it would cost a fault each time.</summary>
    CpuWrites,
}
