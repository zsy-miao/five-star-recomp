// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Present;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>Device slot 81 answers the game's call with the times of the present that carried the token.</summary>
public sealed unsafe class FrameStatisticsTests
{
    private const uint GameTypes = 0x11100;
    private const uint Room = 6;
    private const ulong Token = 0x74;

    [Fact]
    public void A_presented_token_gets_its_present_and_display_entries_and_another_gets_none()
    {
        var statistics = new FrameStatistics();
        statistics.Record(Token, 1, called: 100, queued: 200, flipped: 300, returned: 400);
        var entries = stackalloc FrameStatisticsEntry[(int)Room];
        uint count = Room;

        Assert.Equal(HResult.Ok, statistics.Read(Token, GameTypes, &count, entries));
        Assert.Equal(2u, count);

        Assert.Equal(FrameStatistics.PresentType, entries[0].Type);
        Assert.Equal(200, entries[0].QueueTime);
        Assert.Equal(FrameStatistics.DisplayType, entries[1].Type);
        Assert.Equal(300, entries[1].FlipTime);

        Assert.Equal(0, entries[1].PlaneIndex);

        count = Room;
        Assert.Equal(HResult.Ok, statistics.Read(Token + 1, GameTypes, &count, entries));
        Assert.Equal(0u, count);
    }
}
