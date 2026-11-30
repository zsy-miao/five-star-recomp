// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Translation.Core;
using FiveStar.Shaders.Translation.Structure;

namespace FiveStar.Shaders.Translation.Stages;

/// <summary>
/// The structured form of a program's blocks. A two-phase mesh shader keeps its phase loops: each phase switches on
/// <c>pc</c> over the program entry and the resume points after its barriers, and each case is the structured region
/// up to the next barrier or the end. The switch stays inside <c>[loop] while (pc &lt; PC_YIELD)</c> as in the dispatch
/// form although every case ends at a yield or the end: WARP's shader compiler crashes on the phase loop without it.
/// An <c>if (pc &lt; PC_YIELD)</c> encloses that loop. Without it dxc gives each phase one loop whose header is reached
/// by two back-edges every round (from every switch case and from the barrier tail) through one latch, and that shape
/// hangs NVIDIA GPUs (RTX 3070 and 4090, issue #9); the guard sends the cases forward to the round tail instead.
/// Throws <see cref="StructuringFailedException"/> when the graph cannot be structured.
/// </summary>
internal sealed class StructuredBodyWriter
{
    // Statements inside a case of the phase switch sit two levels below the function body.
    private const int CaseDepth = 2;

    // The dispatch loop starts at pc 0.
    private const long EntryAddress = 0;

    /// <summary>The steps of one round from a case to a case its region shares (<see cref="Shared"/>).</summary>
    private const string Hops = "pc_hops";

    private static readonly AsyncLocal<bool> Unshared = new();

    private readonly TranslationState _state;

    /// <summary>Whether translations on this flow copy shared regions into every case (the differential tests' other side).</summary>
    internal static bool SharedDisabled
    {
        get => Unshared.Value;
        set => Unshared.Value = value;
    }

    public StructuredBodyWriter(TranslationState state)
    {
        _state = state;
    }

    /// <summary>The whole program as structured statements.</summary>
    public List<string> Program()
    {
        var graph = new FlowGraph(_state.Blocks);
        var entry = graph.NodeAt(EntryAddress);

        if (entry is null)
        {
            return [];
        }

        var (guarded, start, selectors) = EntryGuards.Apply(graph, entry.Value);
        var lines = new RegionEmitter(guarded, start, _ => true, LoopGuard.Hex(_state.Stage, _state.Loops)).Emit(0);

        if (selectors > 0)
        {
            lines.Insert(0, "  // control flow: " + Hlsl.Number(selectors) + " cycle(s) entered at several blocks, each given one entry guard");
            lines.Insert(1, "  " + EntryGuards.Declaration(selectors));
        }

        return lines;
    }

    /// <summary>One mesh phase: a switch over the regions; phase 1 (<paramref name="dropOutputs"/>) writes no outputs.</summary>
    public List<string> Phase(bool dropOutputs)
    {
        var graph = new FlowGraph(_state.Blocks);
        var lines = new List<string> { "  if (pc < PC_YIELD) {", "  [loop] while (pc < PC_YIELD) {", "    switch (pc) {" };
        Func<string, bool> keep = dropOutputs ? line => !MeshDeclarations.WritesOutput(line) : _ => true;

        if (_state.AnyLaneExchanges.Count > 0 && !SharedDisabled)
        {
            graph = Shared(graph);
        }

        if (graph.Count > _state.Blocks.Count + 1)
        {
            lines.Insert(0, $"  uint {Hops} = 0;");
        }

        foreach (var entry in RegionEntries(graph))
        {
            lines.Add($"    case {Hlsl.Hex(graph.Blocks[entry].Address)}: {{");
            lines.Add("      pc = PC_END;");
            lines.AddRange(new RegionEmitter(graph, entry, keep, LoopGuard.Hex(_state.Stage, _state.Loops)).Emit(CaseDepth));
            lines.Add("    } break;");
        }

        lines.Add("    default: pc = PC_END; break;");
        lines.Add("    }");
        lines.Add("  }");
        lines.Add("  }");

        return lines;
    }

    /// <summary>
    /// The graph with each block the regions of two cases reach a case of its own, entered from them through a block that
    /// sets <c>pc</c> to it (the phase loop then runs that case in the same round): without it each case copies the code
    /// after their meeting point, and a program with many exchanges (Waves.AnyLaneExchange) inside loops copied its
    /// tail into every case after them (MS_VS_Transform_e74ae427: five copies of 7,600 lines). A round takes at most the
    /// dispatch form's block steps of such steps (<see cref="Hops"/>), then the thread ends. The graph itself when no
    /// block is shared.
    /// </summary>
    private FlowGraph Shared(FlowGraph graph)
    {
        var entries = RegionEntries(graph);
        var count = entries.Count;
        int[] owners;

        while (true)
        {
            var (owner, heads) = Owners(graph, entries);
            owners = owner;

            if (heads.Count == 0)
            {
                break;
            }

            entries.AddRange(heads);
        }

        if (entries.Count == count)
        {
            return graph;
        }

        return WithSteps(graph, entries, owners);
    }

    /// <summary>
    /// The case of each block (-1: none) when every case's region stops at the other cases, and the blocks that more
    /// than one region reaches where they first meet (a predecessor is reached by other cases).
    /// </summary>
    private static (int[] Owners, List<int> Heads) Owners(FlowGraph graph, List<int> entries)
    {
        var reached = new List<int>[graph.Count];
        var index = entries.Select((node, position) => (node, position)).ToDictionary(entry => entry.node, entry => entry.position);

        foreach (var (entry, position) in index)
        {
            var pending = new Stack<int>([entry]);
            var seen = new HashSet<int>();

            while (pending.Count > 0)
            {
                var node = pending.Pop();

                if (node == graph.End || !seen.Add(node) || (node != entry && index.ContainsKey(node)))
                {
                    continue;
                }

                (reached[node] ??= []).Add(position);
                graph.Successors[node].ToList().ForEach(pending.Push);
            }
        }

        var heads = new HashSet<int>();

        for (var node = 0; node < graph.End; node++)
        {
            if (reached[node] is null)
            {
                continue;
            }

            foreach (var next in graph.Successors[node].Where(next => next != graph.End && IsShared(reached[next])))
            {
                if (!reached[node]!.Order().SequenceEqual(reached[next]!.Order()))
                {
                    heads.Add(next);
                }
            }
        }

        var owners = reached.Select(Owner).ToArray();

        return (owners, heads.Order().ToList());
    }

    /// <summary>Whether more than one case reaches a block.</summary>
    private static bool IsShared(List<int>? cases)
    {
        return cases is not null && cases.Count > 1;
    }

    /// <summary>The one case that reaches a block, or -1.</summary>
    private static int Owner(List<int>? cases)
    {
        if (cases is null || cases.Count != 1)
        {
            return -1;
        }

        return cases[0];
    }

    /// <summary>The graph with every edge into another region's case going through a block that sets <c>pc</c> to it.</summary>
    private FlowGraph WithSteps(FlowGraph graph, List<int> entries, int[] owners)
    {
        var cap = LoopGuard.DispatchHex(_state.Stage, _state.Loops);
        var blocks = graph.Blocks.ToList();
        var steps = new Dictionary<int, int>();
        var cases = entries.Select((node, position) => (node, position)).ToDictionary(entry => entry.node, entry => entry.position);

        foreach (var head in entries.Where(node => node < graph.End).Distinct())
        {
            var address = graph.Blocks[head].Address;
            var line = $"  if (++{Hops} > {cap}) {{ loop_cap_hit(0u, {cap}); pc = PC_END; }} else {{ pc = {Hlsl.Hex(address)}; }}";
            steps[head] = blocks.Count;
            blocks.Add(new CodeBlock(-1 - steps.Count, [line], new BlockExit(BlockExitKind.Yield, address, null, null)));
        }

        var end = blocks.Count;
        var successors = new int[end + 1][];
        successors[end] = [];

        for (var node = 0; node < end; node++)
        {
            if (node >= graph.End)
            {
                successors[node] = [end];

                continue;
            }

            successors[node] = [.. graph.Successors[node].Select(next => Step(next, node))];
        }

        return FlowGraph.WithEdges(blocks, successors);

        int Step(int next, int node)
        {
            if (next == graph.End)
            {
                return end;
            }

            if (cases.TryGetValue(next, out var position) && position != owners[node] && owners[node] >= 0)
            {
                return steps[next];
            }

            return next;
        }
    }

    /// <summary>The program entry and every block a barrier resumes at.</summary>
    private static List<int> RegionEntries(FlowGraph graph)
    {
        var entries = new List<int>();
        var entry = graph.NodeAt(EntryAddress);

        if (entry is not null)
        {
            entries.Add(entry.Value);
        }

        foreach (var block in graph.Blocks.Where(block => block.Exit.Kind == BlockExitKind.Yield))
        {
            var target = block.Exit.Target;
            var resume = target is null ? null : graph.NodeAt(target.Value);

            if (resume is not null && !entries.Contains(resume.Value))
            {
                entries.Add(resume.Value);
            }
        }

        return entries;
    }
}
