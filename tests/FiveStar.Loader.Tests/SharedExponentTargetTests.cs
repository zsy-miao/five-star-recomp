// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.D3D12X;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// A Series S's GPU-written R9G9B9E5 texture (the desktop has no render target or UAV of that format) is made in R32_UINT, the same
/// 32 bits; a read-only one and a buffer keep their format.
/// </summary>
public sealed class SharedExponentTargetTests
{
    private const int Texture2D = 3;
    private const int SharedExponent = 67;
    private const int R32Uint = 42;
    private const int AllowRenderTarget = 0x1;
    private const int AllowUnorderedAccess = 0x4;

    [Fact]
    public void A_GPU_written_shared_exponent_texture_is_made_in_R32_UINT()
    {
        Assert.Equal(R32Uint, Target(Texture2D, SharedExponent, AllowUnorderedAccess));
        Assert.Equal(R32Uint, Target(Texture2D, SharedExponent, AllowUnorderedAccess | AllowRenderTarget));
        Assert.Equal(R32Uint, Target(Texture2D, SharedExponent, AllowRenderTarget));
    }

    [Fact]
    public void Other_descs_keep_their_format()
    {
        Assert.Equal(SharedExponent, Target(Texture2D, SharedExponent, 0));
        Assert.Equal(SharedExponent, Target(ResourceDescription.BufferDimension, SharedExponent, AllowUnorderedAccess));
        Assert.Equal(R32Uint, Target(Texture2D, R32Uint, AllowUnorderedAccess));
    }

    [Fact]
    public unsafe void Such_a_target_is_made_without_a_clear_value_of_its_console_format()
    {
        byte* clear = stackalloc byte[FiveStar.Loader.Shims.D3D12X.Resources.DepthViewDescriptions.ClearValueSize];
        byte* copy = stackalloc byte[FiveStar.Loader.Shims.D3D12X.Resources.DepthViewDescriptions.ClearValueSize];
        *(int*)clear = SharedExponent;

        Assert.True(FiveStar.Loader.Shims.D3D12X.Resources.DepthViewDescriptions.ClearValue(clear, copy, R32Uint) == null);
        Assert.True(FiveStar.Loader.Shims.D3D12X.Resources.DepthViewDescriptions.ClearValue(clear, copy, SharedExponent) != null);
    }

    private static int Target(int dimension, int format, int flags)
    {
        return DesktopResourceDescriptions.SharedExponentTarget(new ResourceDescription { Dimension = dimension, Format = format, Flags = flags });
    }
}
