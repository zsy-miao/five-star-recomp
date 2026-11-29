// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>Tests that set the process-wide submission epochs and presents run apart from every other test.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CopyLifetimeState
{
    public const string Name = "CopyLifetimes";
}
