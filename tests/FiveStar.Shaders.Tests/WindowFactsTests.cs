// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Translation.Waves;
using Xunit;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// The window analysis's facts of values equal to the console's on the active lanes (ValueFact.ActiveExact): a value
/// written under <c>if (active)</c> from such inputs is the console's there whatever the inactive lanes keep, until EXEC
/// grows; and a read of another lane gets no such credit.
/// </summary>
public sealed class WindowFactsTests
{
    private const int Threads = 128;

    [Fact]
    public void A_value_written_on_active_lanes_is_the_consoles_there_until_exec_grows()
    {
        var state = Run(
            "active = active && (v5 == 0u);",
            "v8 = vw_count(active);",
            "if (active) v8 = 5u;");

        Assert.Equal(0u, state.Get("v8").Exact);
        Assert.Equal(ValueFact.AllBits, state.Get("v8").OnActive);

        // A mask inside EXEC built from it is the console's: lanes outside EXEC are clear in both.
        Apply(state, "m_s4 = active && (v8 == 5u);");
        Assert.True(state.Get("m_s4").IsExact);

        // EXEC grows: lanes active now kept another value, so nothing is known of them.
        Apply(state, "active = m_s0;");
        Assert.Equal(0u, state.Get("v8").OnActive);

        Apply(state, "m_s6 = active && (v8 == 5u);");
        Assert.False(state.Get("m_s6").IsExact);
    }

    [Fact]
    public void A_read_of_another_lane_is_not_credited_with_the_active_lanes_facts()
    {
        var state = Run(
            "active = active && (v5 == 0u);",
            "v8 = vw_count(active);",
            "if (active) v8 = 5u;",
            "if (active) v10 = vw_read(v8, 0u);",
            "if (active) v11 = v8 + 1u;");

        Assert.Equal(0u, state.Get("v10").OnActive);
        Assert.Equal(ValueFact.AllBits, state.Get("v11").OnActive);
    }

    [Fact]
    public void Without_an_exact_exec_a_guarded_write_proves_nothing()
    {
        var state = Run(
            "active = active && (vw_count(active) == 3u);",
            "v8 = vw_count(active);",
            "if (active) v8 = 5u;");

        Assert.Equal(0u, state.Get("v8").OnActive);
    }

    private static WindowState Run(params string[] statements)
    {
        var state = new WindowState();

        foreach (var statement in statements)
        {
            Apply(state, statement);
        }

        return state;
    }

    private static void Apply(WindowState state, string statement)
    {
        new StatementTransfer(state, Threads).Apply(WindowStatement.Parse(statement));
    }
}
