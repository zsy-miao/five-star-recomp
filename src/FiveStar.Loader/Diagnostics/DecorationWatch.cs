// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Diagnostics;

/// <summary>
/// <c>--watch-decorations</c> (debug, this executable only): every <see cref="SampleEvery"/> presents the state of the
/// ped decoration atlas manager, read from the game image's globals. Its update (0x14328c090) stamps the atlases once
/// (0x141749f80, byte 0x1487ba1a0 set), then bakes the slots in its bake list (count 0x1487b29bc), which 0x140fbeba0
/// fills from a queue (count 0x1487b09b4) of slot entries whose +0x34 byte 0x1454e1b40 found set, keeping those whose
/// +0x28 handle 0x1405b67e0 resolves to a loaded ped. The slots: a table at 0x1487a1150 (row pointers, then two counts),
/// 56-byte entries. Logged: the init flag, queue and bake counts, and per slot state counts with the first entries.
/// </summary>
internal static unsafe class DecorationWatch
{
    public const long SampleEvery = 150;

    private const string ExecutableSuffix = ".exe";

    private const ulong TableRva = 0x87A1150;
    private const ulong QueueRva = 0x87B09B4;
    private const ulong BakeRva = 0x87B29BC;
    private const ulong InitRva = 0x87BA1A0;

    /// <summary>The GPU's tile requests as the CPU copied them from the readback ring (0x140fbf540): 510 keys, then a count.</summary>
    private const ulong FeedbackRva = 0x87B2B08;
    private const ulong FeedbackCountRva = 0x87B3304;

    /// <summary>The pending tile requests (0x140fbed20 inserts, 0x1454e1f00 assigns) and the virtual texture's tile counts.</summary>
    private const ulong RequestsRva = 0x87A1174;
    private const ulong SizeRva = 0x87B3358;
    private const int KeysShown = 4;

    private const ulong RowsOffset = 8;
    private const ulong ColumnsOffset = 12;
    private const int EntryBytes = 56;
    private const int DirtyOffset = 52;
    private const int HandleOffset = 40;
    private const int StateOffset = 36;
    private const int FirstPairOffset = 8;
    private const int EntriesShown = 3;
    private const int MaxRows = 64;
    private const int MaxColumns = 64;

    /// <summary>Whether <c>--watch-decorations</c> is on.</summary>
    public static bool Enabled { get; set; }

    /// <summary>The game executable's base, found at the first sample.</summary>
    private static nint Base { get; set; }

    /// <summary>Logs the manager's state every <see cref="SampleEvery"/> presents.</summary>
    public static void Sample(LoaderLog log, long frame)
    {
        if (!Enabled || frame % SampleEvery != 0)
        {
            return;
        }

        if (Base == 0)
        {
            Base = Shims.ShimContext.Runtime.Images.All.FirstOrDefault(image => image.Name.EndsWith(ExecutableSuffix, StringComparison.OrdinalIgnoreCase))?.Base ?? 0;
        }

        ulong table = Read<ulong>(TableRva);
        uint rows = Read<uint>(TableRva + RowsOffset);
        uint columns = Read<uint>(TableRva + ColumnsOffset);
        var text = new StringBuilder($"  [decorations] present {frame}: stamped {Read<byte>(InitRva)}, queue {Read<uint>(QueueRva)}, bake list {Read<uint>(BakeRva)}, feedback {Read<uint>(FeedbackCountRva)} (first keys {Keys()}), pending requests {Read<uint>(RequestsRva)}, tiles 0x{Read<ulong>(SizeRva):x}, slots {rows}x{columns} at 0x{table:x}");
        AppendSlots(text, table, Math.Min(rows, MaxRows), Math.Min(columns, MaxColumns));
        log.Info(text.ToString());
    }

    private static void AppendSlots(StringBuilder text, ulong table, uint rows, uint columns)
    {
        int dirty = 0;
        int handled = 0;
        int stated = 0;
        int shown = 0;
        byte* entry = stackalloc byte[EntryBytes];

        for (uint row = 0; row < rows && table != 0; row++)
        {
            ulong line = ReadAt<ulong>(table + (row * sizeof(ulong)));

            for (uint column = 0; column < columns && line != 0; column++)
            {
                if (!Copy(line + (column * EntryBytes), entry, EntryBytes))
                {
                    continue;
                }

                if (entry[DirtyOffset] == 1)
                {
                    dirty++;
                }

                if (*(int*)(entry + StateOffset) != -1)
                {
                    stated++;
                }

                if (*(uint*)(entry + HandleOffset) == 0)
                {
                    continue;
                }

                handled++;

                if (shown++ < EntriesShown)
                {
                    text.Append($"; slot ({row},{column}): {Convert.ToHexString(new ReadOnlySpan<byte>(entry, EntryBytes))}");
                }
            }
        }

        text.Append($"; {dirty} marked for a bake, {handled} with a handle, {stated} with state != -1 (pair at +{FirstPairOffset})");
    }

    private static string Keys()
    {
        var keys = new string[KeysShown];

        for (int i = 0; i < KeysShown; i++)
        {
            keys[i] = $"0x{Read<uint>(FeedbackRva + (ulong)(i * sizeof(uint))):x}";
        }

        return string.Join(' ', keys);
    }

    private static T Read<T>(ulong rva)
        where T : unmanaged
    {
        return ReadAt<T>((ulong)Base + rva);
    }

    private static T ReadAt<T>(ulong address)
        where T : unmanaged
    {
        T value = default;
        _ = Copy(address, (byte*)&value, sizeof(T));

        return value;
    }

    private static bool Copy(ulong address, byte* into, int bytes)
    {
        nuint done = 0;

        return Kernel32.ReadProcessMemory(Kernel32.GetCurrentProcess(), (nint)address, into, (nuint)bytes, &done) != 0 && done == (nuint)bytes;
    }
}
