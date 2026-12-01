// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Tests.Toolchain;
using FiveStar.Shaders.Tests.Warp;
using Xunit;
using Xunit.Abstractions;

namespace FiveStar.Shaders.Tests;

/// <summary>
/// The runtime's <c>f32tof16_rne</c> (f32 to f16, to nearest even, by f32 arithmetic) against the integer conversion it
/// replaced, both in one compute program that counts the inputs on which they differ. A sample of boundaries, ties in
/// every binade and pseudo-random values runs on any adapter; with FIVESTAR_TEST_ADAPTER=hardware all 2^32 inputs run as
/// well (16 dispatches of 2^28), and the test writes how many it compared and on how many the hardware's own
/// <c>f32tof16</c> differs from both.
/// </summary>
public sealed class HalfRoundingTests : IClassFixture<WarpFixture>
{
    private const int ResultSlot = 2;
    private const int ValueSlot = 3;
    private const int HardwareWave = 32;
    private const int GroupThreads = 64;
    private const int SgprCount = 12;
    private const int SampleGroups = 16;
    private const int SamplePerThread = 256;
    private const int AllGroupsX = 256;
    private const int AllGroupsY = 64;
    private const int AllPerThread = 256;
    private const int AllDispatches = 16;

    private const string Program = """
        #include "rdna_prelude.hlsli"
        // The integer conversion: the rounding bits of the f32's mantissa decide, ties to the even half.
        uint f32tof16_integer(float f) {
            uint u = asuint(f); uint s = (u >> 16) & 0x8000u; uint a = u & 0x7fffffffu;
            if (a > 0x7f800000u) return s | 0x7e00u;
            if (a >= 0x477ff000u) return s | 0x7c00u;
            if (a < 0x38800000u) {
                if (a < 0x33000000u) return s;
                uint e = a >> 23; uint m = (a & 0x7fffffu) | 0x800000u; uint sh = 126u - e;
                uint q = m >> sh; uint rem = m & ((1u << sh) - 1u); uint hf = 1u << (sh - 1u);
                return s | (q + ((rem > hf || (rem == hf && (q & 1u))) ? 1u : 0u));
            }
            uint r = a - 0x38000000u; uint q = r >> 13; uint rem = r & 0x1fffu;
            return s | (q + ((rem > 0x1000u || (rem == 0x1000u && (q & 1u))) ? 1u : 0u));
        }
        // result[0] counts the inputs on which the two conversions differ, result[1] is the least of them, result[2]
        // the inputs compared, result[3] those on which the hardware's f32tof16 differs from the integer one. Mode 0
        // reads the inputs from the buffer; mode 1 takes consecutive bit patterns from first.
        [numthreads(64, 1, 1)]
        void main(uint3 gid : SV_GroupID, uint gi : SV_GroupIndex) {
            RWByteAddressBuffer result = ResourceDescriptorHeap[2];
            ByteAddressBuffer values = ResourceDescriptorHeap[3];
            uint mode = values.Load(0u), first = values.Load(4u), count = values.Load(8u), row = values.Load(12u);
            uint thread = (gid.y * row + gid.x) * 64u + gi;
            uint wrong = 0u, least = 0xffffffffu, other = 0u;
            for (uint i = 0u; i < count; i++) {
                uint index = thread * count + i;
                uint u = first + index;
                if (mode == 0u) u = values.Load(16u + index * 4u);
                float f = asfloat(u);
                uint integer = f32tof16_integer(f);
                if (integer != f32tof16_rne(f)) { wrong++; least = min(least, u); }
                if (integer != f32tof16(f)) other++;
            }
            if (wrong != 0u) { result.InterlockedAdd(0u, wrong); result.InterlockedMin(4u, least); }
            result.InterlockedAdd(8u, count);
            result.InterlockedAdd(12u, other);
        }
        """;

    private readonly WarpFixture _fixture;
    private readonly ITestOutputHelper _output;

    public HalfRoundingTests(WarpFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    // dxc, and the DXIL backend the loader compiles with.
    [WarpTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_arithmetic_conversion_equals_the_integer_one_on_boundaries_ties_and_a_sample(bool direct)
    {
        var values = Sample();
        uint[] words = [0, 0, SamplePerThread, SampleGroups, .. values];

        var result = Run(Shader(direct), words, SampleGroups, 1);

        Assert.Equal((uint)values.Length, result[2]);
        Assert.True(result[0] == 0, $"{result[0]} inputs differ, the least 0x{result[1]:x8}");
    }

    [WarpTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_arithmetic_conversion_equals_the_integer_one_on_every_f32(bool direct)
    {
        // 2^32 inputs: minutes on WARP, under a second on a GPU (FIVESTAR_TEST_ADAPTER=hardware).
        if (_fixture.ComputeWaveSize < HardwareWave)
        {
            _output.WriteLine($"not run: {_fixture.ComputeWaveSize}-lane waves (WARP)");

            return;
        }

        var shader = Shader(direct);
        var (compared, other) = (0L, 0L);

        for (var dispatch = 0u; dispatch < AllDispatches; dispatch++)
        {
            var first = dispatch << 28;
            var result = Run(shader, [1, first, AllPerThread, AllGroupsX], AllGroupsX, AllGroupsY);

            Assert.Equal(1u << 28, result[2]);
            Assert.True(result[0] == 0, $"from 0x{first:x8}: {result[0]} inputs differ, the least 0x{result[1]:x8}");
            compared += result[2];
            other += result[3];
        }

        _output.WriteLine($"{compared} inputs compared on {_fixture.ComputeWaveSize}-lane waves, none differ; the hardware's f32tof16 differs from them on {other}");
    }

    private byte[] Shader(bool direct)
    {
        return _fixture.Workbench.Compile("cs_half_rounding", Program, "cs", direct);
    }

    private uint[] Run(byte[] shader, uint[] words, int groupsX, int groupsY)
    {
        var result = new BufferResource(ResultSlot, [0, uint.MaxValue, 0, 0], Writable: true);
        var values = new BufferResource(ValueSlot, words, Writable: false);
        var bindings = new Bindings { UserSgprs = new uint[SgprCount], Buffers = [result, values] };

        return _fixture.Runner.Compute(new ComputeJob(shader, groupsX, groupsY, 1, bindings)).Buffers[ResultSlot];
    }

    /// <summary>
    /// Bit patterns around every boundary of the conversion, the ties of every binade with an even and an odd result
    /// below them, and pseudo-random patterns up to one input per thread and step.
    /// </summary>
    private static uint[] Sample()
    {
        var values = new List<uint>();
        uint[] boundaries =
        [
            0x00000000, 0x00000001, 0x007fffff, 0x00800000, 0x33000000, 0x33800000, 0x38000000, 0x387fe000, 0x38800000,
            0x38801000, 0x3f800000, 0x477fe000, 0x477ff000, 0x47800000, 0x7f7fffff, 0x7f800000, 0x7fc00000, 0x7fffffff,
        ];

        foreach (var boundary in boundaries)
        {
            for (var offset = -3; offset <= 3; offset++)
            {
                var value = unchecked((uint)(boundary + offset)) & 0x7fffffffu;
                values.AddRange([value, value | 0x80000000u]);
            }
        }

        // Binades 2^-26 .. 2^16: the half's last place is bit 13 of the f32 in a normal binade, higher in a subnormal one.
        for (var exponent = 101u; exponent <= 143u; exponent++)
        {
            for (var place = 13; place <= 24; place++)
            {
                var half = 1u << (place - 1);
                var last = (1u << place) & 0x7fffffu;

                foreach (var mantissa in (uint[])[half, half | last, half - 1, half + 1, (half | last) - 1, (half | last) + 1, 0x7ff000u | half, 0x7fffffu])
                {
                    var value = (exponent << 23) | (mantissa & 0x7fffffu);
                    values.AddRange([value, value | 0x80000000u]);
                }
            }
        }

        var state = 0x12345678u;

        while (values.Count < SampleGroups * GroupThreads * SamplePerThread)
        {
            state = unchecked((state * 1664525u) + 1013904223u);
            values.Add(state);
        }

        return [.. values.Take(SampleGroups * GroupThreads * SamplePerThread)];
    }
}
