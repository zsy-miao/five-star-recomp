// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>The layout of a census file's <c>S</c> lines: <see cref="StorageMetric"/> values, then the BCPack codec groups.</summary>
public static class StorageMetrics
{
    /// <summary>Fields per BCPack codec: pages, stored bytes, decoded bytes, decode ticks.</summary>
    public const int CodecFields = 4;

    /// <summary>BCPack codecs (DSTORAGE_BCPACK_MODE 1 to 7).</summary>
    public const int Codecs = 7;

    public const int Pages = 0;
    public const int InBytes = 1;
    public const int OutBytes = 2;
    public const int Ticks = 3;

    /// <summary>Values per line.</summary>
    public static int Count => (int)StorageMetric.BcPackBase + (Codecs * CodecFields);

    /// <summary>The index of <paramref name="field"/> of BCPack <paramref name="codec"/> (1 to 7).</summary>
    public static int Codec(int codec, int field)
    {
        return (int)StorageMetric.BcPackBase + ((codec - 1) * CodecFields) + field;
    }
}
