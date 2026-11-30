// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>Runs statements on a <see cref="WindowState"/>; an effect that may differ from the console's is a reason to stop.</summary>
internal sealed partial class StatementTransfer
{
    private const string AllocationProbe = "WaveIsFirstLane";

    private readonly WindowState _state;
    private readonly int _threads;

    public StatementTransfer(WindowState state, int threads)
    {
        _state = state;
        _threads = threads;
    }

    // Compute: braces still open of a compound guarded by EXEC (an atomic continues its guard on the next line).
    private int _guardDepth;

    /// <summary>Applies one statement; null, or why its effect may not be the console's.</summary>
    public string? Apply(WindowStatement statement)
    {
        var guarded = statement.IsGuarded;

        if (_state.Compute)
        {
            guarded |= _guardDepth > 0 || statement.IsActiveGuarded;
            _guardDepth = _guardDepth > 0 || statement.IsActiveGuarded ? Math.Max(0, _guardDepth + statement.OpenBraces) : 0;
        }

        if (statement.Parts.Count > 0)
        {
            // A compound of assignments (the halves of a 64-bit result): each keeps the facts an assignment keeps.
            foreach (var part in statement.Parts)
            {
                Apply(part);
            }

            return null;
        }

        if (statement.Kind is StatementKind.Effect or StatementKind.Other)
        {
            return Opaque(statement, guarded);
        }

        if (statement.Kind == StatementKind.Guarded)
        {
            AssignGuarded(statement.Target, statement.Value);
        }
        else if (statement.Kind == StatementKind.Assign && statement.IsMask)
        {
            AssignMask(statement.Target, statement.Value);
        }
        else if (statement.Kind == StatementKind.Assign)
        {
            AssignValue(statement.Target, statement.Value);
        }

        return null;
    }

    /// <summary>
    /// A lane mask. One inside an exact EXEC is exact when it is the console's on a window holding an active lane: on
    /// a window without one, both are empty there.
    /// </summary>
    private void AssignMask(string target, string value)
    {
        var kind = MaskAlgebra.KindOf(value, _state);
        var fact = ValueRules.Condition(value, _state);
        var active = _state.Get(WindowNames.Active);
        var full = value == "true" || (WindowNames.IsMask(value) && _state.Get(value).Full);
        var nonEmpty = full || (WindowNames.IsMask(value) && _state.Get(value).NonEmpty);
        var exact = fact.Exact;

        if (ValueFact.IsSubset(kind) && active.IsExact)
        {
            // Lanes outside EXEC are clear in both: what the condition is on the active lanes decides.
            exact = fact.Held | OnActiveLanes(value, () => ValueRules.Condition(value, _state)).Exact;
        }

        if (target == WindowNames.Active)
        {
            AssignExec(exact, nonEmpty, full, (active.Full || ValueFact.IsSubset(kind)) && exact == ValueFact.AllBits);

            return;
        }

        var uniform = Bits(MaskAlgebra.IsActiveUniform(value, _state));
        var allUniform = Bits(kind == MaskKind.Uniform);

        _state.Set(target, new ValueFact(exact, fact.Held, uniform, allUniform, kind, nonEmpty, null) { Full = full });
    }

    /// <summary>A new EXEC; on a window known to hold one of its lanes, what was exact given that is exact.</summary>
    private void AssignExec(uint exact, bool nonEmpty, bool full, bool shrinks)
    {
        _state.ExecChanging(shrinks);
        _state.Set(WindowNames.Active, ValueFact.Scalar with { Exact = exact, Held = exact, Kind = MaskKind.ActiveAnd, NonEmpty = nonEmpty, Full = full });

        if (nonEmpty && exact == ValueFact.AllBits)
        {
            _state.HoldsActiveLane();
        }
    }

    private void AssignValue(string target, string value)
    {
        var fact = ValueRules.Evaluate(value, _state, _threads);
        var onActive = OnActiveLanes(value, () => ValueRules.Evaluate(value, _state, _threads)).Exact;

        if (WindowNames.IsScalar(target))
        {
            fact = fact with { Uniform = ValueFact.AllBits, AllUniform = ValueFact.AllBits, Kind = MaskKind.Uniform };
        }

        _state.Set(target, fact with { ActiveExact = onActive });
    }

    /// <summary>
    /// <c>if (active) target = value</c>: active lanes take the value, the others keep theirs. A lane writes only when
    /// the window holds an active lane, so the value needs to be the console's only then.
    /// </summary>
    private void AssignGuarded(string target, string value)
    {
        var fact = ValueRules.Evaluate(value, _state, _threads);
        var onActive = OnActiveLanes(value, () => ValueRules.Evaluate(value, _state, _threads)).Exact;
        var old = _state.Get(target);
        var (exact, held) = (0u, 0u);

        if (_state.Get(WindowNames.Active).Full)
        {
            // Every lane is active: every lane takes the value, as an unguarded write.
            _state.Set(target, fact with { Kind = MaskKind.Other, ActiveExact = onActive });

            return;
        }

        if (!_state.Get(WindowNames.Active).IsExact)
        {
            // The window's active lanes may not be the console's: what they take says nothing.
            onActive = 0;
        }
        else
        {
            (exact, held) = (fact.Held & old.Exact, fact.Held & old.Held);
        }

        // The active lanes take the value (exact there when the inputs are on those lanes), the others keep theirs.
        _state.Set(target, new ValueFact(exact, held, fact.Uniform, 0, MaskKind.Other, false, null) { ActiveExact = onActive });
    }

    /// <summary>
    /// A statement of another shape: an effect must read only console values (a guarded one only those it reads when
    /// the window holds an active lane); what it assigns is exact when everything read is. What a statement that is
    /// not an effect (a resource query, a load chosen by a class switch) assigns is uniform when everything it reads
    /// is, as an assignment's value; an effect's results (an atomic's old value) are each lane's own.
    /// </summary>
    private string? Opaque(WindowStatement statement, bool isGuarded)
    {
        var calls = statement.Calls.Where(call => !statement.IsAllocation || call != AllocationProbe).ToList();
        var window = calls.Any(call => ValueRules.IsWindowCall(call, _state));
        var exact = ValueRules.IsExact(statement.Reads, calls, _state);
        var held = !window && statement.Reads.All(name => _state.Get(name).IsHeld);

        // A guarded effect runs on the active lanes only: inputs the console's there are enough.
        var onActive = !ActiveLaneFacts.Disabled && !window && !OtherLanePattern().IsMatch(statement.Text) && statement.Reads.All(name => _state.Get(name).OnActive == ValueFact.AllBits);
        var guardedHeld = isGuarded && _state.Get(WindowNames.Active).IsExact && (held || onActive);
        var (uniform, allUniform) = (false, false);

        string? reason = null;

        if (statement.Kind == StatementKind.Effect && !exact && !guardedHeld)
        {
            reason = $"effect on values the window may not share with the console: {statement.Text}";
        }

        if (statement.Kind == StatementKind.Other && !window && !calls.Any(WindowNames.IsLaneFunction) && !statement.Reads.Any(WindowNames.IsLaneInput))
        {
            uniform = statement.Reads.All(name => _state.Get(name).IsActiveUniform);

            // A guarded write leaves the inactive lanes' values: equal on all lanes only when all are active.
            // A switch with if (active) inside each case is guarded too.
            var guarded = isGuarded || statement.Reads.Contains(WindowNames.Active);
            allUniform = uniform && (!guarded || _state.Get(WindowNames.Active).Full)
                && statement.Reads.All(name => _state.Get(name).AllUniform == ValueFact.AllBits);
        }

        if (statement.IsAllocation)
        {
            _state.Allocated = true;
        }

        // Assigned even with a reason: the facts-only pass (WindowAnalysis.EntryFacts) goes on past it.
        foreach (var target in statement.Assigned)
        {
            Assigned(target, Bits(exact), Bits(held), Bits(uniform), Bits(allUniform));
        }

        return reason;
    }

    /// <summary>
    /// <paramref name="evaluate"/> with each value's bits equal to the console's on the active lanes read as exact; as it is
    /// when <paramref name="text"/> reads another lane (a lane read or a quad operation may read an inactive one).
    /// </summary>
    private ValueFact OnActiveLanes(string text, Func<ValueFact> evaluate)
    {
        if (ActiveLaneFacts.Disabled)
        {
            return ValueFact.Unknown;
        }

        if (OtherLanePattern().IsMatch(text))
        {
            return evaluate();
        }

        _state.ActiveLanes = true;

        try
        {
            return evaluate();
        }
        finally
        {
            _state.ActiveLanes = false;
        }
    }

    private void Assigned(string target, uint exact, uint held, uint uniform, uint allUniform)
    {
        if (target == WindowNames.Active)
        {
            _state.ExecChanging(false);
            _state.Set(target, ValueFact.Scalar with { Exact = exact, Held = exact, Kind = MaskKind.ActiveAnd });

            return;
        }

        if (WindowNames.IsScalar(target))
        {
            _state.Set(target, ValueFact.Scalar with { Exact = exact, Held = held });

            return;
        }

        _state.Set(target, new ValueFact(exact, held, uniform, allUniform, MaskKind.Other, false, null));
    }

    private static uint Bits(bool all)
    {
        if (all)
        {
            return ValueFact.AllBits;
        }

        return 0;
    }

    // A read of another lane: by number (vw_read, vw_read_fill) or of a quad neighbour.
    [GeneratedRegex(@"\b(?:vw_read\w*|quad_perm|Quad\w+)\(")]
    private static partial Regex OtherLanePattern();
}
