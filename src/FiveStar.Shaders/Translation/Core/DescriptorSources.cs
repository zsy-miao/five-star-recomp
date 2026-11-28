// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using FiveStar.Shaders.Disassembly;

namespace FiveStar.Shaders.Translation.Core;

/// <summary>
/// Where the V# of each buffer access may come from: the scalar loads whose result reaches the access in its four
/// registers along some path (each named by the V#'s byte offset in what the load reads, so two loads of one table
/// entry are one V#), or the program's input registers. Compilers reuse descriptor registers: <c>s[0:3]</c> can hold
/// a read-only V# for a load and then the V# of the buffer a store writes, so the registers alone do not tell whether
/// a load reads a buffer the program writes. The registers' other writes (and an indirect jump anywhere) make an
/// access's source unknown (null); such accesses keep the per-register rule.
/// </summary>
internal static class DescriptorSources
{
    private const int ResourceOperand = 2;
    private const int OffsetOperand = 2;
    private const int DescriptorDwords = 4;
    private const int BytesPerDword = 4;
    private const string Unknown = "?";
    private const string HexPrefix = "0x";

    /// <summary>The possible sources of every buffer access with an SGPR V#, by instruction address (null: unknown).</summary>
    public static Dictionary<int, IReadOnlySet<string>?> Find(IReadOnlyList<Instruction> instructions)
    {
        var parsed = instructions.Select(Split).ToList();
        var bases = new HashSet<int>();

        for (var index = 0; index < instructions.Count; index++)
        {
            var resource = Resource(parsed[index]);

            if (resource is not null)
            {
                bases.Add(resource.Value);
            }
        }

        var sources = new Dictionary<int, IReadOnlySet<string>?>();

        if (bases.Count == 0)
        {
            return sources;
        }

        var states = Followable(instructions) ? Flow(instructions, parsed, bases) : null;

        for (var index = 0; index < instructions.Count; index++)
        {
            var resource = Resource(parsed[index]);

            if (resource is null)
            {
                continue;
            }

            IReadOnlySet<string>? source = null;

            var state = states?[index];

            if (state is not null && state.TryGetValue(resource.Value, out var set) && !set.Contains(Unknown))
            {
                source = set;
            }

            sources[instructions[index].Address] = source;
        }

        return sources;
    }

    /// <summary>
    /// Whether every control transfer is a direct branch to an instruction: indirect jumps and other branch forms
    /// leave the paths unknown.
    /// </summary>
    private static bool Followable(IReadOnlyList<Instruction> instructions)
    {
        var addresses = instructions.Select(instruction => (long)instruction.Address).ToHashSet();

        foreach (var instruction in instructions)
        {
            var mnemonic = instruction.Mnemonic;

            if (BranchTargets.IsBranch(mnemonic))
            {
                if (!addresses.Contains(BranchTargets.Target(instruction.Text)))
                {
                    return false;
                }

                continue;
            }

            if (mnemonic is "s_setpc_b64" or "s_swappc_b64" or "s_call_b64" || mnemonic.StartsWith("s_cbranch", StringComparison.Ordinal)
                || mnemonic.StartsWith("s_subvector_loop", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The sources each V# base may hold before every instruction (null for unreachable instructions).</summary>
    private static Dictionary<int, HashSet<string>>?[] Flow(IReadOnlyList<Instruction> instructions, List<(string Mnemonic, List<string> Arguments)> parsed, HashSet<int> bases)
    {
        var count = instructions.Count;
        var byAddress = new Dictionary<long, int>();

        for (var index = 0; index < count; index++)
        {
            byAddress[instructions[index].Address] = index;
        }

        var states = new Dictionary<int, HashSet<string>>?[count];
        states[0] = bases.ToDictionary(register => register, register => new HashSet<string> { $"input:s{register}" });
        var work = new Stack<int>();
        work.Push(0);

        while (work.Count > 0)
        {
            var index = work.Pop();
            var after = Transfer(states[index]!, parsed[index], bases);

            foreach (var next in Successors(instructions, parsed, byAddress, index))
            {
                if (Merge(ref states[next], after))
                {
                    work.Push(next);
                }
            }
        }

        return states;
    }

    private static IEnumerable<int> Successors(IReadOnlyList<Instruction> instructions, List<(string Mnemonic, List<string> Arguments)> parsed, Dictionary<long, int> byAddress, int index)
    {
        var mnemonic = parsed[index].Mnemonic;

        if (BranchTargets.IsBranch(mnemonic) && byAddress.TryGetValue(BranchTargets.Target(instructions[index].Text), out var target))
        {
            yield return target;
        }

        if (mnemonic is "s_branch" or "s_endpgm" || index + 1 >= instructions.Count)
        {
            yield break;
        }

        yield return index + 1;
    }

    private static bool Merge(ref Dictionary<int, HashSet<string>>? state, Dictionary<int, HashSet<string>> incoming)
    {
        if (state is null)
        {
            state = incoming.ToDictionary(pair => pair.Key, pair => new HashSet<string>(pair.Value));

            return true;
        }

        var changed = false;

        foreach (var (register, set) in incoming)
        {
            var target = state[register];
            var before = target.Count;
            target.UnionWith(set);
            changed |= target.Count != before;
        }

        return changed;
    }

    /// <summary>The sources after one instruction: a scalar load into a V#'s registers names its source, other writes make it unknown.</summary>
    private static Dictionary<int, HashSet<string>> Transfer(Dictionary<int, HashSet<string>> before, (string Mnemonic, List<string> Arguments) instruction, HashSet<int> bases)
    {
        var (mnemonic, arguments) = instruction;
        var after = before;

        foreach (var first in bases)
        {
            var touches = Touches(arguments, first);

            if (touches.Count == 0)
            {
                continue;
            }

            // A buffer access only reads its V#; a scalar load only reads its pointer operands.
            if (IsBufferAccess(mnemonic) && touches.All(position => position == ResourceOperand))
            {
                continue;
            }

            if (IsScalarLoad(mnemonic) && !touches.Contains(0))
            {
                continue;
            }

            if (ReferenceEquals(after, before))
            {
                after = before.ToDictionary(pair => pair.Key, pair => pair.Value);
            }

            var source = Unknown;

            if (IsScalarLoad(mnemonic))
            {
                source = LoadSource(arguments, first) ?? Unknown;
            }

            after[first] = [source];
        }

        return after;
    }

    private static List<int> Touches(List<string> arguments, int first)
    {
        var touches = new List<int>();

        for (var position = 0; position < arguments.Count; position++)
        {
            var register = OperandParser.TryParseRegister(arguments[position]);

            if (register is not null && register.Kind == OperandKind.Scalar && register.Low <= first + DescriptorDwords - 1 && register.High >= first)
            {
                touches.Add(position);
            }
        }

        return touches;
    }

    /// <summary>The V#'s byte offset in what an s_load or s_buffer_load reads, when its destination holds the whole V#.</summary>
    private static string? LoadSource(List<string> arguments, int first)
    {
        var destination = OperandParser.TryParseRegister(arguments[0]);

        if (destination is null || first < destination.Low || first + DescriptorDwords - 1 > destination.High || arguments.Count <= OffsetOperand)
        {
            return null;
        }

        long offset;
        var text = arguments[OffsetOperand].Trim();

        if (text == "null")
        {
            offset = 0;
        }
        else if (text.StartsWith(HexPrefix, StringComparison.Ordinal) && long.TryParse(text[HexPrefix.Length..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            offset = hex;
        }
        else if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset))
        {
            return null;
        }

        return $"load:{offset + ((first - destination.Low) * BytesPerDword)}";
    }

    /// <summary>The SGPR base of a buffer access's V#, or null.</summary>
    private static int? Resource((string Mnemonic, List<string> Arguments) instruction)
    {
        if (!IsBufferAccess(instruction.Mnemonic) || instruction.Arguments.Count <= ResourceOperand)
        {
            return null;
        }

        var resource = OperandParser.TryParseRegister(instruction.Arguments[ResourceOperand]);

        if (resource is null || resource.Kind != OperandKind.Scalar)
        {
            return null;
        }

        return resource.Low;
    }

    private static bool IsBufferAccess(string mnemonic)
    {
        return mnemonic.StartsWith("buffer_", StringComparison.Ordinal) || mnemonic.StartsWith("tbuffer_", StringComparison.Ordinal);
    }

    private static bool IsScalarLoad(string mnemonic)
    {
        return mnemonic.StartsWith("s_load_dword", StringComparison.Ordinal) || mnemonic.StartsWith("s_buffer_load_dword", StringComparison.Ordinal);
    }

    private static (string Mnemonic, List<string> Arguments) Split(Instruction instruction)
    {
        var line = instruction.Text.Split(';')[0].Split("//")[0].Trim();
        var at = line.IndexOf(" @T", StringComparison.Ordinal);

        if (at >= 0)
        {
            line = line[..at];
        }

        var space = line.IndexOfAny([' ', '\t']);

        if (space < 0)
        {
            return (line, []);
        }

        return (line[..space], ArgumentList.Split(InstructionModifiers.Strip(line[space..].TrimStart())));
    }
}
