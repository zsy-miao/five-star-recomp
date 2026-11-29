// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Shims.D3D12X.Binding;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// A persistently mapped upload buffer whose CPU range is a console GPU range in the address table: a pointer into it
/// is an address the GPU reads (<see cref="UploadArena"/>, <see cref="ConstantCopies"/>).
/// </summary>
internal static unsafe class UploadBuffers
{
    private const ulong Mebibyte = 1UL << 20;

    /// <summary>D3D12_RESOURCE_STATE_GENERIC_READ, the state of upload buffers.</summary>
    private const int GenericRead = 0xAC3;

    /// <summary>The mapped bytes of a new buffer of <paramref name="capacity"/> bytes; null (warned) when it cannot be made.</summary>
    public static byte* Create(XboxObjects objects, AddressTable addresses, LoaderLog log, ulong capacity, string what)
    {
        var properties = new HeapProperties { Type = HeapProperties.Upload };
        nint buffer = DesktopCalls.CreateBuffer(objects.DesktopDevice, properties, capacity, 0, GenericRead);
        byte* data = buffer == 0 ? null : DesktopCalls.Map(buffer);

        if (data == null)
        {
            log.Warn($"[d3d12_xs] {what}: no upload buffer");

            return null;
        }

        addresses.Add(new AddressRange((ulong)data, capacity, DesktopCalls.GpuAddress(buffer), buffer));
        log.Info($"[d3d12_xs] {what} of {capacity / Mebibyte} MiB at 0x{(ulong)data:x}");

        return data;
    }
}
