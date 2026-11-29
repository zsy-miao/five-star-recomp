// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>How a memory wait ended (<see cref="MemoryWaitTable"/>).</summary>
internal enum WaitOutcome
{
    /// <summary>Memory held the value when the waiting list was submitted.</summary>
    MetAtSubmission,

    /// <summary>
    /// A submission that writes the value was on a queue already: the waiting queue waits for it on the GPU, by its
    /// fence, with no look at memory.
    /// </summary>
    OrderedAfterWriter,

    /// <summary>The queue waited, watched in memory; a list that writes the value was submitted before the waiting list.</summary>
    WriterSubmittedBefore,

    /// <summary>The queue waited; the list that writes the value was submitted after the waiting list, by the same thread.</summary>
    WriterSubmittedAfter,

    /// <summary>As <see cref="WriterSubmittedAfter"/>, by another thread than the one that submitted the waiting list.</summary>
    WriterSubmittedAfterByAnotherThread,

    /// <summary>The queue waited and memory came to hold the value with no list known to write it (the CPU wrote it).</summary>
    MetWithoutWriter,

    /// <summary>Released before memory held the value: an error (<see cref="MemoryWaitReleases"/>).</summary>
    ReleasedUnmet,

    /// <summary>Not waited for: the cell is not readable, or the list could not hold the wait.</summary>
    NotWaitedFor,
}
