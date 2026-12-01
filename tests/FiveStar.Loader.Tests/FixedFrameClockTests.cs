// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Mods;
using FiveStar.Loader.Native;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>--fixed-frame-clock: the stubs at the title's clock reads and the virtual counter they call.</summary>
public sealed unsafe class FixedFrameClockTests
{
    private const long Start = 1_000_000;
    private const long Step = 333_333;

    [Fact]
    public void The_stubs_load_the_counter_into_rdi_and_call_the_read_through_rax()
    {
        nint at = unchecked((nint)0x1122334455667788);

        Assert.Equal([0x48, 0xBF, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11], FixedFrameClock.FrameStub(at));
        Assert.Equal([0x48, 0xB8, 0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11, 0xFF, 0xD0], FixedFrameClock.TimerStub(at));
    }

    [Fact]
    public void The_first_read_of_a_frame_steps_the_count_and_the_second_and_the_timers_read_it_as_it_is()
    {
        long* state = (long*)NativeMemory.AllocZeroed(32);
        state[0] = Start;
        state[1] = Step;

        byte[] stepCode = FixedFrameClock.StepOrReadCode((nint)state);
        nint code = FixedFrameClock.Executable([.. stepCode, .. FixedFrameClock.ReadCode((nint)state)]);
        var stepOrRead = (delegate* unmanaged<long*, int>)code;
        var read = (delegate* unmanaged<long*, int>)(code + stepCode.Length);
        long value;

        try
        {
            // Frame 1: the delta's read steps, the stamp's read and a timer's read see the same count.
            Assert.Equal(1, stepOrRead(&value));
            Assert.Equal(Start + Step, value);
            Assert.Equal(1, stepOrRead(&value));
            Assert.Equal(Start + Step, value);

            Assert.Equal(1, read(&value));
            Assert.Equal(Start + Step, value);

            // Frame 2: one more step, so the frame's delta is one step.
            Assert.Equal(1, stepOrRead(&value));
            Assert.Equal(Start + (2 * Step), value);
            Assert.Equal(2, state[3]);
        }
        finally
        {
            _ = Kernel32.VirtualFree(code, 0, Win32Constants.MemRelease);
            NativeMemory.Free(state);
        }
    }
}
