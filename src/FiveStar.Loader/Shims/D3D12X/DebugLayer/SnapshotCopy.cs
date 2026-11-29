// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// What <c>--snapshot-self-check</c> found differing (<see cref="SnapshotSelfCheck"/>). The descriptor records are
/// counted at the draw, where other threads may still be filling their tables, and again at the recording's submission,
/// where a difference is one the GPU reads.
/// </summary>
internal enum SnapshotCopy
{
    /// <summary>Records of a bound table, as far as the programs read it, that title memory holds otherwise than the window.</summary>
    TableRecords,

    /// <summary>The same past the programs' reach, out to 1,024 records: other tables and data too.</summary>
    RecordsPastReach,

    /// <summary>Records from a root constant that holds a record's window offset (a pointer the game made itself).</summary>
    RecordsAtConstant,

    /// <summary>
    /// For the pipelines named: single records at the heap offsets that the plain data of a bound table holds (a dword
    /// that is a record's offset in the heap; the ped pixel programs load their textures' records that way).
    /// </summary>
    RecordsAtTablePointers,

    /// <summary><see cref="RecordsAtTablePointers"/> at the submission.</summary>
    RecordsAtTablePointersAtSubmission,

    /// <summary>
    /// For the pipelines named: records (of a bound table, or at an offset its data holds) copied from a CPU-only heap
    /// whose desktop descriptor the ring has handed to another view since: the program reads that other view.
    /// </summary>
    RingSlotRecycled,

    /// <summary><see cref="RingSlotRecycled"/> at the submission.</summary>
    RingSlotRecycledAtSubmission,

    /// <summary><see cref="TableRecords"/> at the submission.</summary>
    TableRecordsAtSubmission,

    /// <summary><see cref="RecordsPastReach"/> at the submission.</summary>
    RecordsPastReachAtSubmission,

    /// <summary><see cref="RecordsAtConstant"/> at the submission.</summary>
    RecordsAtConstantAtSubmission,

    /// <summary>The user-data block a draw reads held other dwords than its list's registers at the draw.</summary>
    UserDataAtDraw,

    /// <summary>The block was written over before the recording's submission.</summary>
    UserDataAtSubmission,

    /// <summary>The ring moved more than half its blocks between a recording's first block and its submission.</summary>
    RingDistance,

    /// <summary>A recording submitted again without a Reset: its blocks are as old as its first run.</summary>
    RecordingRunAgain,

    /// <summary>A root address or a buffer record's base without a page in the address map at the draw.</summary>
    AddressUnmapped,

    /// <summary>The same at the submission.</summary>
    AddressUnmappedAtSubmission,

    /// <summary>An address the map reads from another buffer or offset at the submission than at the draw.</summary>
    AddressMoved,

    /// <summary>An ExecuteIndirect's arguments that the address table resolves otherwise at the submission.</summary>
    ArgumentsMoved,

    /// <summary>Indirect records the clamp's work budget ran empty.</summary>
    BudgetRefused,

    /// <summary>Indirect records the clamp ran empty for their size (a mesh record past 65,535 groups, a dispatch past 2^20).</summary>
    CapEmptied,
}
