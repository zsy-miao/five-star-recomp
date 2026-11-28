// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Formats.Memory;

/// <summary>
/// What the census measures of the DirectStorage workers (the <c>S</c> lines of a census file, cumulative, in this
/// order). Times are in Stopwatch ticks of the machine that wrote the file (<see cref="CensusFile.TicksPerSecond"/>).
/// BCPack has one group of <see cref="StorageMetrics.CodecFields"/> per codec 1 to 7 after <see cref="BcPackBase"/>.
/// </summary>
public enum StorageMetric
{
    /// <summary>Requests run.</summary>
    Requests,

    /// <summary>The sum, over the requests run, of the entries submitted and not taken yet when each began: the game's backlog.</summary>
    BacklogSum,

    /// <summary>The largest such backlog.</summary>
    BacklogMax,

    /// <summary>Time the workers waited for their file reads.</summary>
    ReadWaitTicks,

    /// <summary>Time the workers spent on requests (read waits, inflating, decoding, delivery).</summary>
    BusyTicks,

    /// <summary>Zlib requests, their stored and inflated bytes, and the time inflating.</summary>
    ZlibPages,
    ZlibInBytes,
    ZlibOutBytes,
    ZlibTicks,

    /// <summary>Zlib requests whose stored bytes hashed as an earlier one's, and their inflated bytes.</summary>
    ZlibRepeats,
    ZlibRepeatBytes,

    /// <summary>BCPack pages whose stored bytes hashed as an earlier one's, and their decoded bytes: what a cache of decoded pages saves in one boot.</summary>
    BcPackRepeats,
    BcPackRepeatBytes,

    /// <summary>Distinct stored-page hashes seen (zlib and BCPack).</summary>
    DistinctPages,

    /// <summary>The first codec group: pages, stored bytes, decoded bytes, decode ticks of BCPack codec 1; codecs 2 to 7 follow.</summary>
    BcPackBase,
}
