// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims;

/// <summary>A copy between a page of a default heap (<see cref="XMemPlainPages"/>) and the section page of the frame mapped there.</summary>
/// <param name="Heap">The default heap.</param>
/// <param name="HeapOffset">The page's offset in the heap.</param>
/// <param name="Section">The chunk of the frame's section.</param>
/// <param name="SectionOffset">The frame's page offset in that section.</param>
/// <param name="InPage">The first byte copied, from the page's start.</param>
/// <param name="Bytes">The bytes copied.</param>
/// <param name="Back">From the heap to the section (after the GPU's submitted work); else from the section to the heap.</param>
internal readonly record struct XMemPlainCopy(nint Heap, ulong HeapOffset, XMemPageChunk Section, ulong SectionOffset, ulong InPage, ulong Bytes, bool Back);
