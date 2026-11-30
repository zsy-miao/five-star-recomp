// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Shaders.Translation.Waves;

/// <summary>
/// What is known about one HLSL variable of a translated program on a hardware wave that holds part of the console wave.
/// <paramref name="Exact"/>: the bits that equal the console's value (on every lane of the window).
/// <paramref name="Held"/>: the bits that equal the console's when the window holds an active lane (EXEC only shrank
/// since: a lane active now was active then); a superset of <paramref name="Exact"/>.
/// <paramref name="Uniform"/>: the bits that are equal on every active lane of the console wave.
/// <paramref name="AllUniform"/>: the bits that are equal on every lane of the console wave.
/// <paramref name="Kind"/>: for a lane mask, how it relates to <c>active</c>.
/// <paramref name="NonEmpty"/>: a lane mask with at least one lane set in this hardware wave.
/// </summary>
internal readonly record struct ValueFact(uint Exact, uint Held, uint Uniform, uint AllUniform, MaskKind Kind, bool NonEmpty, long? Constant)
{
    public const uint AllBits = uint.MaxValue;

    /// <summary>A value known only to be what the console computes.</summary>
    public static ValueFact ExactValue => new(AllBits, AllBits, 0, 0, MaskKind.Other, false, null);

    /// <summary>A value that may differ from the console's.</summary>
    public static ValueFact Unknown => new(0, 0, 0, 0, MaskKind.Other, false, null);

    /// <summary>A value equal everywhere and to the console's (a scalar register, a literal).</summary>
    public static ValueFact Scalar => new(AllBits, AllBits, AllBits, AllBits, MaskKind.Uniform, false, null);

    /// <summary>A lane mask with every lane set (EXEC after <c>s_mov exec, -1</c>, or a copy of it).</summary>
    public bool Full { get; init; }

    /// <summary>A lane mask as an integer (a ballot) whose bit for each lane of the window is the console's.</summary>
    public bool OwnBits { get; init; }

    /// <summary>
    /// For <see cref="OwnBits"/>: the kind of the mask the integer is a ballot of (a uniform mask's ballot read back by
    /// <c>lane_bit</c> is uniform too); null when unknown.
    /// </summary>
    public MaskKind? BallotOf { get; init; }

    /// <summary>
    /// For <see cref="BallotOf"/>: EXEC shrank after the ballot was taken. The mask is still its uniform value on the
    /// lanes active now, but it holds lanes outside EXEC: read back by <c>lane_bit</c> it is no mask inside EXEC, and an
    /// EXEC restored from it has grown.
    /// </summary>
    public bool BallotWider { get; init; }

    /// <summary>
    /// The bits that equal the console's value on every lane active now in the window (with EXEC itself the console's): a
    /// value written under <c>if (active)</c> from such inputs, whatever the inactive lanes keep. Valid while EXEC only
    /// shrinks; read through <see cref="OnActive"/>, which includes <see cref="Exact"/>.
    /// </summary>
    public uint ActiveExact { get; init; }

    /// <summary>The bits equal to the console's on every active lane: <see cref="ActiveExact"/> and <see cref="Exact"/>.</summary>
    public uint OnActive => ActiveExact | Exact;

    public bool IsExact => Exact == AllBits;

    /// <summary>Each window lane's own bit is the console's.</summary>
    public bool HasOwnBits => OwnBits || IsExact;

    /// <summary>The value is the console's when the window holds an active lane.</summary>
    public bool IsHeld => Held == AllBits;

    /// <summary>The value on every active lane of the console wave is the same.</summary>
    public bool IsActiveUniform => Uniform == AllBits;

    /// <summary>What holds on both of two paths that meet.</summary>
    public static ValueFact Merge(ValueFact first, ValueFact second)
    {
        long? constant = null;

        if (first.Constant == second.Constant)
        {
            constant = first.Constant;
        }

        var exact = first.Exact & second.Exact;
        var held = first.Held & second.Held;
        var uniform = first.Uniform & second.Uniform;
        var allUniform = first.AllUniform & second.AllUniform;
        var nonEmpty = first.NonEmpty && second.NonEmpty;
        var kind = MergeKinds(first.Kind, second.Kind);

        return new ValueFact(exact, held, uniform, allUniform, kind, nonEmpty, constant)
        {
            Full = first.Full && second.Full, OwnBits = first.HasOwnBits && second.HasOwnBits, BallotOf = SameBallot(first, second),
            ActiveExact = first.OnActive & second.OnActive, BallotWider = first.BallotWider || second.BallotWider,
        };
    }

    /// <summary>The ballot's mask kind both facts agree on, or null.</summary>
    private static MaskKind? SameBallot(ValueFact first, ValueFact second)
    {
        if (first.BallotOf == second.BallotOf)
        {
            return first.BallotOf;
        }

        return null;
    }

    private static MaskKind MergeKinds(MaskKind first, MaskKind second)
    {
        if (first == second)
        {
            return first;
        }

        if (IsSubset(first) && IsSubset(second))
        {
            return MaskKind.SubActive;
        }

        return MaskKind.Other;
    }

    /// <summary>A mask that never holds a lane outside active.</summary>
    public static bool IsSubset(MaskKind kind)
    {
        return kind is MaskKind.ActiveAnd or MaskKind.SubActive;
    }
}
