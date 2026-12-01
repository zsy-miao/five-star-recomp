// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>Which fills take an upload slot (<see cref="GpuTextureUploader"/>).</summary>
internal enum UploadSlotKind
{
    /// <summary>The shared ring: the refresh worker's uploads and the frame check's, on the shared queue.</summary>
    Shared,

    /// <summary>A game thread's fill from memory (a texture made, filled before the game's call returns), on the game threads' queue.</summary>
    Game,

    /// <summary>A zero fill from the zero buffer in video memory, on the game threads' queue; no upload buffer.</summary>
    Zero,
}
