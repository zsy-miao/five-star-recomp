// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Pipelines;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Clear values, depth-stencil views and SRVs in the console depth formats (<see cref="DepthFormats"/>), rewritten
/// into a caller's stack copy in the desktop formats; any other desc passes unchanged. A resource made from a
/// console depth format is R32G8X24_TYPELESS, which takes no view without a desc, so a null desc on one becomes the
/// whole-resource view in the depth format (D32_FLOAT_S8X24_UINT, or R32_FLOAT_X8X24_TYPELESS for an SRV); a
/// multisampled one keeps the null desc.
/// </summary>
internal static unsafe class DepthViewDescriptions
{
    /// <summary>Bytes of D3D12_CLEAR_VALUE, D3D12_DEPTH_STENCIL_VIEW_DESC and D3D12_SHADER_RESOURCE_VIEW_DESC (d3d12.h).</summary>
    public const int ClearValueSize = 20;

    /// <summary>DXGI_FORMAT_R9G9B9E5_SHAREDEXP and R32_UINT.</summary>
    private const int SharedExponentFormat = 67;
    private const int R32Uint = 42;
    public const int DepthStencilViewSize = 24;
    public const int ShaderResourceViewSize = 40;

    /// <summary>ID3D12Resource::GetDesc (desktop order: object, then the return buffer).</summary>
    private const int GetDescSlot = 10;

    /// <summary>D3D12_DSV_DIMENSION values for 2D textures and arrays; the D3D12_SRV_DIMENSION ones are one higher.</summary>
    private const int DsvTexture2D = 3;
    private const int DsvTexture2DArray = 4;
    private const int SrvDimensionOffsetFromDsv = 1;

    /// <summary>D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING.</summary>
    private const int DefaultComponentMapping = 0x1688;

    /// <summary>D3D12_TEX2D_ARRAY_DSV.ArraySize (dword 5) and D3D12_TEX2D_ARRAY_SRV.MipLevels and .ArraySize (dwords 5 and 7).</summary>
    private const int DsvArraySizeDword = 5;
    private const int SrvMipLevelsDword = 5;
    private const int SrvArraySizeDword = 7;
    private const int ViewDimensionDword = 1;
    private const int SrvMappingDword = 2;

    /// <summary>D3D12_SRV_DIMENSION_TEXTURE2D and TEXTURE2DARRAY, and the dwords of their PlaneSlice (the union starts at dword 4).</summary>
    private const int SrvTexture2D = 4;
    private const int SrvTexture2DArray = 5;
    private const int SrvTexture2DPlaneDword = 6;
    private const int SrvTexture2DArrayPlaneDword = 8;

    /// <summary>MipLevels -1: every mip from the most detailed.</summary>
    private const int AllMips = -1;

    /// <summary>
    /// The desc to pass for a clear value on a resource created in <paramref name="resourceFormat"/>:
    /// <paramref name="clear"/>, or <paramref name="copy"/> with the desktop depth format or render-target substitute.
    /// </summary>
    [HotPath]
    public static void* ClearValue(void* clear, byte* copy, int resourceFormat)
    {
        if (clear == null)
        {
            return null;
        }

        int format = *(int*)clear;

        // An R9G9B9E5 target made in R32_UINT (DesktopResourceDescriptions.SharedExponentTarget) has no clear color of
        // its format; the clear value is only a hint, so none is given.
        if (format == SharedExponentFormat && resourceFormat == R32Uint)
        {
            return null;
        }

        int desktop = DepthFormats.IsConsoleDepth(format) ? DepthFormats.D32S8 : TargetFormats.View(format, resourceFormat);

        return Patched(clear, copy, ClearValueSize, desktop);
    }

    /// <summary>The desc to pass for a depth-stencil view of <paramref name="resource"/> (a desktop resource).</summary>
    [HotPath]
    public static void* DepthStencilView(nint resource, void* description, byte* copy)
    {
        if (description != null)
        {
            return Patched(description, copy, DepthStencilViewSize, DepthFormats.Desktop(*(int*)description));
        }

        if (!IsDepthFamily(resource, out var desc, out int typed, out _))
        {
            return null;
        }

        new Span<byte>(copy, DepthStencilViewSize).Clear();
        int* dwords = (int*)copy;
        dwords[0] = typed;
        dwords[ViewDimensionDword] = Dimension(desc);

        if (desc.DepthOrArraySize > 1)
        {
            dwords[DsvArraySizeDword] = desc.DepthOrArraySize;
        }

        return copy;
    }

    /// <summary>The desc to pass for an SRV of <paramref name="resource"/> (a desktop resource).</summary>
    [HotPath]
    public static void* ShaderResourceView(nint resource, void* description, byte* copy)
    {
        if (description != null)
        {
            return Planed(Patched(description, copy, ShaderResourceViewSize, DepthFormats.ShaderView(*(int*)description)), copy);
        }

        if (!IsDepthFamily(resource, out var desc, out _, out int shaderView))
        {
            return null;
        }

        new Span<byte>(copy, ShaderResourceViewSize).Clear();
        int* dwords = (int*)copy;
        dwords[0] = shaderView;
        dwords[ViewDimensionDword] = Dimension(desc) + SrvDimensionOffsetFromDsv;
        dwords[SrvMappingDword] = DefaultComponentMapping;
        dwords[SrvMipLevelsDword] = AllMips;

        if (desc.DepthOrArraySize > 1)
        {
            dwords[SrvArraySizeDword] = desc.DepthOrArraySize;
        }

        return copy;
    }

    /// <summary>
    /// Sets the PlaneSlice of the 2D (or 2D array) SRV desc at <paramref name="view"/> to the plane its format reads
    /// (<see cref="DepthFormats.Plane"/>): the desktop takes a stencil-format view only of plane 1 and a depth-format
    /// view only of plane 0. Whether it changed the desc; other formats and dimensions as they are.
    /// </summary>
    [HotPath]
    public static bool SetPlane(int* view)
    {
        int plane = DepthFormats.Plane(view[0]);
        int dword = SrvPlaneDword(view[ViewDimensionDword]);

        if (plane == DepthFormats.NoPlane || dword == 0 || view[dword] == plane)
        {
            return false;
        }

        view[dword] = plane;

        return true;
    }

    /// <summary>The dword of an SRV desc's PlaneSlice for a dimension; 0 for a dimension without one.</summary>
    private static int SrvPlaneDword(int dimension)
    {
        if (dimension == SrvTexture2D)
        {
            return SrvTexture2DPlaneDword;
        }

        if (dimension == SrvTexture2DArray)
        {
            return SrvTexture2DArrayPlaneDword;
        }

        return 0;
    }

    /// <summary><paramref name="view"/> with its plane set (<see cref="SetPlane"/>): in <paramref name="copy"/> for a plane format.</summary>
    [HotPath]
    private static void* Planed(void* view, byte* copy)
    {
        if (DepthFormats.Plane(*(int*)view) == DepthFormats.NoPlane)
        {
            return view;
        }

        if (view != copy)
        {
            Buffer.MemoryCopy(view, copy, ShaderResourceViewSize, ShaderResourceViewSize);
        }

        SetPlane((int*)copy);

        return copy;
    }

    [HotPath]
    private static void* Patched(void* description, byte* copy, int size, int format)
    {
        if (format == *(int*)description)
        {
            return description;
        }

        Buffer.MemoryCopy(description, copy, size, size);
        *(int*)copy = format;

        return copy;
    }

    /// <summary>
    /// Whether <paramref name="resource"/> is a single-sampled R32G8X24_TYPELESS texture (the desktop form of the console
    /// depth formats), with the typed depth format a whole view takes and the SRV format of its depth plane.
    /// </summary>
    [HotPath]
    private static bool IsDepthFamily(nint resource, out ResourceDescription desc, out int typed, out int shaderView)
    {
        desc = default;
        (typed, shaderView) = (0, 0);

        if (resource == 0)
        {
            return false;
        }

        ResourceDescription read;
        _ = ((delegate* unmanaged<nint, ResourceDescription*, ResourceDescription*>)ComObject.Slot(resource, GetDescSlot))(resource, &read);
        desc = read;

        if (read.Format != DepthFormats.R32G8X24Typeless || read.SampleCount > 1)
        {
            return false;
        }

        (typed, shaderView) = (DepthFormats.D32S8, DepthFormats.R32X8X24);

        return true;
    }

    /// <summary>The DSV dimension of a whole 2D texture: an array when it has more than one slice.</summary>
    [HotPath]
    private static int Dimension(ResourceDescription desc)
    {
        if (desc.DepthOrArraySize > 1)
        {
            return DsvTexture2DArray;
        }

        return DsvTexture2D;
    }
}
