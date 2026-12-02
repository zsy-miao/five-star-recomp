// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Host;
using FiveStar.Loader.Shims;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>--console-mode: the value the game's ConsoleMode query reads, answered as RegQueryValueExW answers a REG_DWORD.</summary>
public sealed unsafe class ConsoleModeShimsTests
{
    [Fact]
    public void The_option_names_the_consoles()
    {
        Assert.Equal(ConsoleModeShims.SeriesS, new CommandLineParser(["--console-mode", "series-s"]).Parse().ConsoleMode);
        Assert.Equal(ConsoleModeShims.SeriesX, new CommandLineParser(["--console-mode", "series-x"]).Parse().ConsoleMode);
        Assert.Null(new CommandLineParser([]).Parse().ConsoleMode);
    }

    [Fact]
    public void The_query_answers_a_dword_as_the_registry_does()
    {
        ConsoleModeShims.Value = ConsoleModeShims.SeriesS;
        uint type = 0;
        uint size = 0;

        // Without a buffer: the size and type only.
        Assert.Equal(0, ConsoleModeShims.Dword(&type, null, &size));
        Assert.Equal(4u, type);
        Assert.Equal(4u, size);

        // A short buffer: more data, the size needed.
        byte small = 0;
        size = 1;
        Assert.Equal(234, ConsoleModeShims.Dword(&type, &small, &size));
        Assert.Equal(4u, size);

        uint value = 0;
        size = sizeof(uint);
        Assert.Equal(0, ConsoleModeShims.Dword(&type, (byte*)&value, &size));
        Assert.Equal(0x60u, value);
    }
}
