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
        var state = FactsAfter(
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
        var state = FactsAfter(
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
        var state = FactsAfter(
            "active = active && (vw_count(active) == 3u);",
            "v8 = vw_count(active);",
            "if (active) v8 = 5u;");

        Assert.Equal(0u, state.Get("v8").OnActive);
    }

    [Fact]
    public void Exec_read_back_from_a_ballot_taken_before_it_shrank_has_grown()
    {
        // EXEC saved as ballot halves and shrunk; under the smaller EXEC a value is written and a first lane read.
        var state = FactsAfter(
            "active = active && (v5 == 0u);",
            "m_s24 = active;",
            "s24 = vw_ballot(m_s24).x;",
            "s25 = vw_ballot(m_s24).y;",
            "active = active && (in_gi < 7u);",
            "v8 = vw_count(active);",
            "if (active) v8 = 5u;",
            "if (active) v9 = s3;",
            "s7 = readfirstlane(v9, active);");

        Assert.Equal(ValueFact.AllBits, state.Get("v8").OnActive);
        Assert.True(state.Get("s7").IsHeld);

        // The lanes active again kept v8's other value, and a window may hold one of them and none the first lane was
        // read from.
        Apply(state, "active = lane_bit(s24, s25);");
        Assert.True(state.Get("active").IsExact);
        Assert.Equal(0u, state.Get("v8").OnActive);
        Assert.False(state.Get("s7").IsHeld);
    }

    [Fact]
    public void A_ballot_taken_before_exec_shrank_is_no_mask_inside_exec()
    {
        var state = FactsAfter(
            "active = active && (v5 == 0u);",
            "m_s24 = active;",
            "s24 = vw_ballot(m_s24).x;",
            "s25 = vw_ballot(m_s24).y;",
            "active = active && (in_gi < 7u);",
            "m_s6 = lane_bit(s24, s25);");

        // Still its uniform value on the lanes active now, and each lane's bit the console's.
        Assert.True(state.Get("m_s6").IsExact);
        Assert.True(state.Get("m_s6").IsActiveUniform);
        Assert.False(ValueFact.IsSubset(state.Get("m_s6").Kind));
    }

    [Fact]
    public void Exec_read_back_from_a_ballot_of_itself_keeps_the_active_lanes_facts()
    {
        var state = FactsAfter(
            "active = active && (v5 == 0u);",
            "m_s24 = active;",
            "s24 = vw_ballot(m_s24).x;",
            "s25 = vw_ballot(m_s24).y;",
            "v8 = vw_count(active);",
            "if (active) v8 = 5u;",
            "active = lane_bit(s24, s25);");

        Assert.Equal(ValueFact.AllBits, state.Get("v8").OnActive);
    }

    private static WindowState FactsAfter(params string[] statements)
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
