// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Shims.D3D12X;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// --mesh-record-census: mesh records are counted by their second and third counts, which the console does not read
/// and the desktop multiplies in, per pipeline and per way the call ran.
/// </summary>
public sealed unsafe class MeshRecordCensusTests
{
    private const nint Pipeline = 0x7E570;
    private const uint Stride = 12;

    [Fact]
    public void Records_are_counted_by_their_second_and_third_counts()
    {
        uint[] counts = [1593, 0, 0, 7, 1, 1, 0, 5, 5, 3, 2, 1, 9, 1, 1];
        uint* records = (uint*)NativeMemory.Alloc((nuint)(counts.Length * sizeof(uint)));
        counts.CopyTo(new Span<uint>(records, counts.Length));
        uint limit = 4;
        MeshRecordCensus.Reset();
        MeshRecordCensus.Enabled = true;

        try
        {
            // Five records with a count of four: the fifth is not run and not counted.
            MeshRecordCensus.Note(IndirectPath.Direct, Pipeline, (nint)records, Stride, 5, (nint)(&limit));
            MeshRecordCensus.NoteCall(Pipeline, 4, 1, 1);
            MeshRecordCensus.Note(IndirectPath.Clamped, Pipeline, 0, Stride, 1, 0);
            var lines = MeshRecordCensus.Lines().ToList();

            Assert.Contains(lines, line => line.EndsWith("Direct: 1 calls, 4 records: 1 (x, 1, 1), 1 with x = 0, 1 with a second or third count of 0, 1 with one above 1, last (1593, 0, 0), last above (3, 2, 1)", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.EndsWith("Called: 1 calls, 1 records: 1 (x, 1, 1), 0 with x = 0, 0 with a second or third count of 0, 0 with one above 1", StringComparison.Ordinal));
            Assert.Contains("2 mesh draws, 1 more not read; records (x, 1, 1) 2, x = 0 1, a second or third count of 0 1, one above 1 1; by path (draws/records with a 0/with one above 1) Direct 1/1/1, Called 1/0/0: ", MeshRecordCensus.Summary, StringComparison.Ordinal);
        }
        finally
        {
            MeshRecordCensus.Enabled = false;
            MeshRecordCensus.Reset();
            NativeMemory.Free(records);
        }
    }

    [Fact]
    public void A_checked_direct_record_with_another_second_or_third_count_than_one_is_counted()
    {
        uint* records = stackalloc uint[] { 7, 1, 1, 0, 0, 0, 1593, 0, 0 };
        IndirectDirect.Reset();

        try
        {
            // (7, 1, 1) and an empty record are as the desktop needs them; (1593, 0, 0) would draw nothing run direct.
            IndirectDirect.Check((nint)records);
            IndirectDirect.Check((nint)(records + 3));
            IndirectDirect.Check((nint)(records + 6));
            IndirectDirect.Check(0);

            Assert.Contains("1 of 3 checked first records had a second or third count other than 1 (last (1593, 0, 0))", IndirectDirect.Summary, StringComparison.Ordinal);
        }
        finally
        {
            IndirectDirect.Reset();
        }
    }

    [Fact]
    public void Nothing_is_reported_when_off()
    {
        Assert.Empty(MeshRecordCensus.Summary);
        Assert.Empty(MeshRecordCensus.Lines());
    }
}
