// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Memory;
using FiveStar.Loader.Native;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>The write guards' handler code on a real armed page: the write goes on and is noted once.</summary>
public sealed unsafe class WriteGuardsTests
{
    private const uint PageBytes = 0x10000;

    [Fact]
    public void A_write_to_an_armed_page_goes_on_is_noted_once_and_reads_never_fault()
    {
        // The handler stays registered for the test host: only armed pages are taken.
        WriteGuards.Enabled = true;
        byte[] code = [.. WriteGuards.EntryCode(), 0x31, 0xC0, 0xC3];
        WriteGuards.Enabled = false;
        nint handler = Kernel32.VirtualAlloc(0, (nuint)code.Length, Win32Constants.MemReserveCommit, Win32Constants.PageExecuteReadWrite);
        Marshal.Copy(code, 0, handler, code.Length);

        _ = Kernel32.AddVectoredExceptionHandler(1, handler);
        nint page = Kernel32.VirtualAlloc(0, PageBytes * 2, Win32Constants.MemReserveCommit, Win32Constants.PageReadWrite);
        WriteGuards.SetRange((ulong)page, (ulong)page + (PageBytes * 2));
        *(int*)page = 7;
        var written = new List<nint>();

        Assert.True(WriteGuards.Arm(page));
        int read = Volatile.Read(ref *(int*)page);
        WriteGuards.Drain(written.Add, () => { });
        Assert.Empty(written);

        *(int*)(page + 0x40) = 42;
        *(int*)(page + 0x80) = 43;
        WriteGuards.Drain(written.Add, () => { });

        Assert.Equal(7, read);
        Assert.Equal(42, *(int*)(page + 0x40));
        Assert.Equal(43, *(int*)(page + 0x80));
        Assert.Equal([page], written);

        // A page of the range left read-only without its bit (issue #64: the game died on such a write at 80 to 90 s):
        // the write goes on too, and the drain reports the page written.
        nint other = page + (nint)PageBytes;
        uint old;
        Assert.NotEqual(0, Kernel32.VirtualProtect(other, PageBytes, Win32Constants.PageReadOnly, &old));
        long unguarded = WriteGuards.Unguarded;

        *(int*)(other + 0x10) = 44;
        written.Clear();
        WriteGuards.Drain(written.Add, () => { });

        Assert.Equal(44, *(int*)(other + 0x10));
        Assert.Equal([other], written);
        Assert.Equal(unguarded + 1, WriteGuards.Unguarded);

        // Arming and disarming one page from two threads never leaves it read-only without its bit.
        ArmAndDisarmTogether(page);
        _ = Kernel32.VirtualFree(page, 0, Win32Constants.MemRelease);
    }

    private static void ArmAndDisarmTogether(nint page)
    {
        const int Rounds = 2000;
        var arming = new Thread(() =>
        {
            for (int i = 0; i < Rounds; i++)
            {
                _ = WriteGuards.Arm(page);
            }
        });
        var disarming = new Thread(() =>
        {
            for (int i = 0; i < Rounds; i++)
            {
                _ = WriteGuards.Disarm(page);
                WriteGuards.Drain(_ => { }, () => { });
            }
        });

        arming.Start();
        disarming.Start();
        arming.Join();
        disarming.Join();

        MemoryBasicInformation info;
        _ = Kernel32.VirtualQueryEx(Kernel32.GetCurrentProcess(), page, &info, (nuint)sizeof(MemoryBasicInformation));
        Assert.True(info.Protect != Win32Constants.PageReadOnly || WriteGuards.Guarded(page), "read-only without its bit");
    }
}
