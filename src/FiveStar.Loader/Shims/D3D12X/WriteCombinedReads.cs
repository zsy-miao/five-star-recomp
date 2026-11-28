// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Reads of write-combined memory (a GPU upload heap's mapping, <see cref="BarHeapMemory"/>) with streaming loads
/// (MOVNTDQA, SSE4.1), which fetch a whole 64-byte line per access: on an RTX 4090's BAR about 1.2 GB/s, where a plain
/// copy reads about 50 MB/s.
/// </summary>
internal static unsafe class WriteCombinedReads
{
    private const int VectorBytes = 16;
    private const int LineVectors = 4;
    private const int TwoVectors = VectorBytes * 2;
    private const int ThreeVectors = VectorBytes * 3;

    /// <summary>Copies <paramref name="bytes"/> bytes from write-combined <paramref name="source"/> to <paramref name="destination"/>.</summary>
    public static void Copy(byte* source, byte* destination, ulong bytes)
    {
        if (!Sse41.IsSupported)
        {
            Buffer.MemoryCopy(source, destination, bytes, bytes);

            return;
        }

        // The bytes before the first 16-byte boundary, then whole lines, then the rest, the edges one by one.
        ulong head = Math.Min(bytes, (VectorBytes - ((ulong)source % VectorBytes)) % VectorBytes);
        Buffer.MemoryCopy(source, destination, head, head);
        ulong done = head;

        for (; done + (VectorBytes * LineVectors) <= bytes; done += VectorBytes * LineVectors)
        {
            var a = Sse41.LoadAlignedVector128NonTemporal(source + done);
            var b = Sse41.LoadAlignedVector128NonTemporal(source + done + VectorBytes);
            var c = Sse41.LoadAlignedVector128NonTemporal(source + done + TwoVectors);
            var d = Sse41.LoadAlignedVector128NonTemporal(source + done + ThreeVectors);

            Vector128.Store(a, destination + done);
            Vector128.Store(b, destination + done + VectorBytes);
            Vector128.Store(c, destination + done + TwoVectors);
            Vector128.Store(d, destination + done + ThreeVectors);
        }

        for (; done + VectorBytes <= bytes; done += VectorBytes)
        {
            Vector128.Store(Sse41.LoadAlignedVector128NonTemporal(source + done), destination + done);
        }

        Buffer.MemoryCopy(source + done, destination + done, bytes - done, bytes - done);
    }
}
