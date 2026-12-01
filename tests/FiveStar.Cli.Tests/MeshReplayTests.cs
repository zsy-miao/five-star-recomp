// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Cli.Shader;
using FiveStar.Graphics;
using FiveStar.Graphics.Replay;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;

namespace FiveStar.Cli.Tests;

/// <summary>
/// `fivestar shader replay` of a captured mesh draw: the mesh program runs in its replay's compute form, each group
/// writing its vertex records, triangles and counts to a slot of its own, so the same program replays to the same
/// words however its groups were scheduled, and another form that emits other geometry is reported as differing.
/// </summary>
public sealed class MeshReplayTests : IDisposable
{
    private const int Groups = 4;
    private const int Threads = 64;
    private const uint Vertices = 40;
    private const uint Triangles = 30;
    private const uint InputIndex = 10;
    private const uint FallbackTable = 2;

    // A mesh program in the translator's shape: the Out struct, the entry point, the output counts in g_ms_nv/g_ms_np.
    private const string Program = """
        cbuffer UserData : register(b0) { uint4 user[32]; };
        struct Out {
          float4 pos : SV_Position;
          float4 color : TEXCOORD0;
        };
        struct MSPrim { bool cull : SV_CullPrimitive; };
        groupshared uint g_ms_nv, g_ms_np, g_ms_alloc;
        [numthreads(64, 1, 1)]
        [outputtopology("triangle")]
        void main(uint3 in_gid : SV_GroupID, uint in_gi : SV_GroupIndex, out vertices Out verts[64], out indices uint3 tris[64], out primitives MSPrim prims[64]) {
          if (in_gi == 0) { g_ms_nv = user[0].x; g_ms_np = user[0].y; }
          GroupMemoryBarrierWithGroupSync();
          SetMeshOutputCounts(g_ms_nv, g_ms_np);
          ByteAddressBuffer input = ResourceDescriptorHeap[user[1].x];
          float v = asfloat(input.Load((in_gid.x * 64 + in_gi) * 4));
          if (in_gi < g_ms_nv) { verts[in_gi].pos = float4(v, in_gi, in_gid.x, 1); verts[in_gi].color = float4(v * 2, 0, 0, 1); }
          if (in_gi < g_ms_np) { tris[in_gi] = uint3(in_gi, (in_gi + 1) % g_ms_nv, (in_gi + 2) % g_ms_nv); prims[in_gi].cull = false; }
        }
        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fivestar-mesh-replay-" + Guid.NewGuid().ToString("N"));

    [DxcFact]
    public void The_same_mesh_program_replays_to_the_same_geometry_and_another_form_differs()
    {
        using var device = GpuDevice.CreateWarp(debugLayer: false);
        var (folder, capture) = WriteCapture();
        var saved = Path.Combine(_folder, "saved");

        // The captured form, its outputs saved as the reference.
        var first = ReplayCommand.Replay(device, folder, capture, ReplayCandidate.Captured(folder, capture, Compiler()), runs: 2, tolerance: null, shown: 4);
        Directory.CreateDirectory(saved);

        foreach (var (id, bytes) in first.Outcome.Outputs)
        {
            File.WriteAllBytes(Path.Combine(saved, id + ".bin"), bytes);
        }

        Assert.Equal($"{Groups} of {Groups} groups wrote {Groups * Vertices} vertices and {Groups * Triangles} triangles", MeshReplayOutputs.Summary(first.Outcome.Outputs[MeshReplayOutputs.Counts]));

        // The same HLSL again: every output the same word for word.
        var same = Path.Combine(_folder, "same.hlsl");
        File.WriteAllText(same, Program);
        var again = ReplayCommand.Replay(device, folder, capture, ReplayCandidate.FromHlsl(folder, capture, same, Compiler()), runs: 1, tolerance: null, shown: 4, expected: saved);
        Assert.Equal(3, again.Differences.Count(difference => MeshReplayOutputs.Ids.Contains(difference.Resource)));
        Assert.All(again.Differences, difference => Assert.True(difference.Same, $"{difference.Resource}: {difference.Differing} dwords differ"));

        // A form that writes another colour: the vertex records differ, the triangles and counts do not.
        var changed = Path.Combine(_folder, "changed.hlsl");
        File.WriteAllText(changed, Program.Replace("float4(v * 2, 0, 0, 1)", "float4(v * 3, 0, 0, 1)", StringComparison.Ordinal));
        var other = ReplayCommand.Replay(device, folder, capture, ReplayCandidate.FromHlsl(folder, capture, changed, Compiler()), runs: 1, tolerance: null, shown: 4, expected: saved);
        Assert.False(other.Differences.Single(difference => difference.Resource == MeshReplayOutputs.Vertices).Same);
        Assert.True(other.Differences.Single(difference => difference.Resource == MeshReplayOutputs.Indices).Same);
        Assert.True(other.Differences.Single(difference => difference.Resource == MeshReplayOutputs.Counts).Same);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    /// <summary>The capture of one DispatchMesh(4, 1, 1): an input buffer, the three mesh outputs as the loader sizes them.</summary>
    private (CaptureFolder Folder, DispatchCapture Capture) WriteCapture()
    {
        var folder = new CaptureFolder(_folder);
        var writer = new CaptureWriter(folder);
        var input = Enumerable.Range(0, Groups * Threads).Select(index => BitConverter.SingleToUInt32Bits((index * 0.25f) + 1)).ToArray();
        var inputBytes = MemoryMarshal.AsBytes(input.AsSpan());

        writer.Add(Buffer("input", (ulong)inputBytes.Length), inputBytes, inputBytes);
        writer.View(InputIndex, CapturedViewKind.ShaderResource, "input", Bytes(RawRead(input.Length)));

        var (_, maxVertices, maxPrimitives, stride) = FiveStar.Shaders.Translation.MeshComputeFallback.Shape(Program);
        var (vertices, indices, counts) = MeshReplayOutputs.Bytes(Groups, maxVertices, maxPrimitives, stride);
        ulong[] sizes = [vertices, indices, counts];

        for (var slot = 0; slot < sizes.Length; slot++)
        {
            writer.Add(Buffer(MeshReplayOutputs.Ids[slot], sizes[slot]) with { MeshOutput = true }, [], []);
            writer.View(FallbackTable + (uint)slot, CapturedViewKind.UnorderedAccess, MeshReplayOutputs.Ids[slot], Bytes(RawWrite((int)(sizes[slot] / sizeof(uint)))));
        }

        var hlsl = folder.WriteText("program/program.hlsl", Program);
        var program = new CapturedProgram("MS_Synthetic", "ms", null, hlsl, null, null);
        uint[] userData = [Vertices, Triangles, 0, 0, InputIndex];

        return (folder, writer.Finish("PS_Synthetic + MS_Synthetic", program, userConstants: false, userData, [new CapturedDispatch(Groups, 1, 1)], FallbackTable));
    }

    private static CapturedResource Buffer(string id, ulong bytes)
    {
        return new CapturedResource(id, "test buffer", CapturedResource.BufferDimension, bytes, 1, 1, 1, 0, 0, bytes, null, null);
    }

    private static ShaderResourceViewDescription RawRead(int dwords)
    {
        return new ShaderResourceViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView { NumElements = (uint)dwords, Flags = BufferShaderResourceViewFlags.Raw },
        };
    }

    private static UnorderedAccessViewDescription RawWrite(int dwords)
    {
        return new UnorderedAccessViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView { NumElements = (uint)dwords, Flags = BufferUnorderedAccessViewFlags.Raw },
        };
    }

    private static byte[] Bytes<T>(T description)
        where T : unmanaged
    {
        return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref description, 1)).ToArray();
    }

    private static FiveStar.Shaders.Compilation.IShaderCompiler Compiler()
    {
        return ShaderTools.Compiler(new CommandArguments([], new HashSet<string>()), retry: false);
    }
}
