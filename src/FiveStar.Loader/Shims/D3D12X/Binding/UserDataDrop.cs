// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>Why a root argument had no user SGPR to go to (<see cref="UserData.Write"/>).</summary>
internal enum UserDataDrop
{
    /// <summary>The bind point has no root signature, or one whose layout is not known.</summary>
    NoLayout,

    /// <summary>The root signature has fewer parameters.</summary>
    NoParameter,

    /// <summary>The parameter has fewer dwords.</summary>
    NoDword,

    /// <summary>The parameter's SGPR lies past the user data.</summary>
    PastUserData,
}
