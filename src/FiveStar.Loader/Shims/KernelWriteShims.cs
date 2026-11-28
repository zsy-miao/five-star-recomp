// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims;

/// <summary>
/// The game's file reads with <c>--texture-convert-once</c>: the kernel writes a read's buffer itself, and a write into a
/// page the write guards made read-only would fail (ERROR_NOACCESS) instead of faulting. Before the read, the guarded
/// pages of the buffer are made writable again and the textures over them polled (<see cref="D3D12X.Resources.TextureConversion.KernelWrites"/>);
/// then the call passes through to kernel32 unchanged. Removed unless the option is on (<see cref="Names"/>).
/// </summary>
internal static unsafe partial class KernelWriteShims
{
    /// <summary>winerror.h ERROR_NOACCESS: the kernel could not write the buffer.</summary>
    private const int NoAccess = 998;

    /// <summary>The shims, as "module!symbol" for <see cref="ShimTable.Disable"/>.</summary>
    public static readonly string[] Names = ["*!ReadFile", "*!ReadFileEx"];

    [Shim("*", "ReadFile", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static int ReadFile(nint file, byte* buffer, uint bytes, uint* read, FileOverlapped* overlapped)
    {
        try
        {
            D3D12X.Resources.TextureConversion.KernelWrites((ulong)buffer, bytes);
            int result = Kernel32.ReadFile(file, buffer, bytes, read, overlapped);
            Done(result, buffer, bytes);

            return result;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "KernelWriteShims.ReadFile");

            return default;
        }
    }

    [Shim("*", "ReadFileEx", SetsLastError = true)]
    [UnmanagedCallersOnly]
    private static int ReadFileEx(nint file, byte* buffer, uint bytes, FileOverlapped* overlapped, nint completion)
    {
        try
        {
            D3D12X.Resources.TextureConversion.KernelWrites((ulong)buffer, bytes);
            int result = Kernel32.ReadFileEx(file, buffer, bytes, overlapped, completion);
            Done(result, buffer, bytes);

            return result;
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "KernelWriteShims.ReadFileEx");

            return default;
        }
    }

    /// <summary>Hands the read's error on; ERROR_NOACCESS (a buffer the kernel could not write) is logged once.</summary>
    private static void Done(int result, byte* buffer, uint bytes)
    {
        int error = Marshal.GetLastPInvokeError();
        ShimContext.Runtime.LastError.Set(error);

        if (result == 0 && error == NoAccess)
        {
            ShimContext.Runtime.D3D12X.Warnings.Warn("read-noaccess", $"[texture fill] a file read into 0x{(ulong)buffer:x} ({bytes} bytes) failed with ERROR_NOACCESS");
        }
    }
}
