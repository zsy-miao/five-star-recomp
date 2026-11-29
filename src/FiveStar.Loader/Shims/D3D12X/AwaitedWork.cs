// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// GPU work a thread of the shim's is about to block on (<see cref="MemoryWaits.CpuBlocked"/>,
/// <see cref="MemoryWaits.Starves"/>): the queue, named by its wrapper, its desktop queue or its shim fence, and how
/// far (the value of the queue's shim fence, <see cref="ListSubmissions"/>; <see cref="Everything"/> for all of it).
/// </summary>
internal readonly record struct AwaitedWork(nint Queue, nint Inner, nint Fence, ulong Value)
{
    /// <summary>Every submission made so far.</summary>
    public const ulong Everything = ulong.MaxValue;

    /// <summary>Submissions of the queue wrapper <paramref name="queue"/> up to <paramref name="value"/>.</summary>
    public static AwaitedWork OnQueue(nint queue, ulong value) => new(queue, 0, 0, value);

    /// <summary>Everything submitted to the desktop queue <paramref name="inner"/>.</summary>
    public static AwaitedWork OnInner(nint inner) => new(0, inner, 0, Everything);

    /// <summary>Submissions up to <paramref name="value"/> of the queue whose shim fence is <paramref name="fence"/>.</summary>
    public static AwaitedWork BehindFence(nint fence, ulong value) => new(0, 0, fence, value);
}
