// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;

namespace FiveStar.Loader.Shims;

/// <summary>
/// <c>--console-mode series-s|series-x</c>: the console the game reads from
/// <c>HKLM\Software\Microsoft\Windows NT\CurrentVersion\OEM</c> value ConsoleMode (sub_1455DEB88; 0x60 is a Series S for
/// sub_140075140, which some 60 callers ask: smaller textures, half-resolution targets, halved pools). A PC has no such
/// key, so the game runs as no Series S. The open of that key returns a key of ours and the query of ConsoleMode the
/// value chosen; every other call passes through to advapi32. Removed unless the option is on (<see cref="Names"/>).
/// </summary>
internal static unsafe partial class ConsoleModeShims
{
    /// <summary>The ConsoleMode values: 0x60 a Series S, 0x58 ('X') a Series X.</summary>
    public const uint SeriesS = 0x60;
    public const uint SeriesX = 0x58;

    /// <summary>The shims, as "module!symbol" for <see cref="ShimTable.Disable"/>.</summary>
    public static readonly string[] Names = ["*!RegOpenKeyW", "*!RegQueryValueExW", "*!RegCloseKey"];

    private const string Advapi = "advapi32";
    /// <summary>HKEY_LOCAL_MACHINE: (HKEY)(LONG)0x80000002, sign-extended.</summary>
    private const int LocalMachine = unchecked((int)0x80000002);
    private const string OemKey = @"Software\Microsoft\Windows NT\CurrentVersion\OEM";
    private const string ValueName = "ConsoleMode";
    private const int Success = 0;
    private const int NotFound = 2;
    private const int MoreData = 234;
    private const uint DwordType = 4;

    /// <summary>The key handed out for the OEM key: an address of ours, never a registry handle.</summary>
    private static readonly nint OemHandle = (nint)NativeMemory.Alloc(1);

    /// <summary>The value the game reads.</summary>
    public static uint Value { get; set; } = SeriesS;

    [Shim("*", "RegOpenKeyW")]
    [UnmanagedCallersOnly]
    private static int RegOpenKeyW(nint key, char* subKey, nint* result)
    {
        try
        {
            if (key == (nint)LocalMachine &&subKey != null && result != null && string.Equals(new string(subKey), OemKey, StringComparison.OrdinalIgnoreCase))
            {
                *result = OemHandle;

                return Success;
            }

            return OpenKey(key, subKey, result);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "ConsoleModeShims.RegOpenKeyW");

            return NotFound;
        }
    }

    [Shim("*", "RegQueryValueExW")]
    [UnmanagedCallersOnly]
    private static int RegQueryValueExW(nint key, char* name, uint* reserved, uint* type, byte* data, uint* size)
    {
        try
        {
            if (key != OemHandle)
            {
                return QueryValue(key, name, reserved, type, data, size);
            }

            if (name == null || !string.Equals(new string(name), ValueName, StringComparison.OrdinalIgnoreCase))
            {
                return NotFound;
            }

            return Dword(type, data, size);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "ConsoleModeShims.RegQueryValueExW");

            return NotFound;
        }
    }

    [Shim("*", "RegCloseKey")]
    [UnmanagedCallersOnly]
    private static int RegCloseKey(nint key)
    {
        try
        {
            if (key == OemHandle)
            {
                return Success;
            }

            return CloseKey(key);
        }
        catch (Exception exception)
        {
            UnmanagedGuard.Caught(exception, "ConsoleModeShims.RegCloseKey");

            return Success;
        }
    }

    /// <summary>The chosen value as a REG_DWORD, as RegQueryValueExW answers: the size alone without a buffer, more data for a short one.</summary>
    internal static int Dword(uint* type, byte* data, uint* size)
    {
        if (type != null)
        {
            *type = DwordType;
        }

        if (data != null && (size == null || *size < sizeof(uint)))
        {
            if (size != null)
            {
                *size = sizeof(uint);
            }

            return MoreData;
        }

        if (data != null)
        {
            *(uint*)data = Value;
        }

        if (size != null)
        {
            *size = sizeof(uint);
        }

        return Success;
    }

    [DllImport(Advapi, EntryPoint = "RegOpenKeyW", CharSet = CharSet.Unicode)]
    private static extern int OpenKey(nint key, char* subKey, nint* result);

    [DllImport(Advapi, EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode)]
    private static extern int QueryValue(nint key, char* name, uint* reserved, uint* type, byte* data, uint* size);

    [DllImport(Advapi, EntryPoint = "RegCloseKey")]
    private static extern int CloseKey(nint key);
}
