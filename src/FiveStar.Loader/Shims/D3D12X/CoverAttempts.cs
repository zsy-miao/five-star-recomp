// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The allocations (or windows of them) <see cref="XboxGameMemoryBuffers"/> tried to cover with a buffer, each once. A
/// thread that asks while another covers the same one waits for it and gets its result: told "tried already" at once,
/// it looked the address up before the range was added and bound nothing for that draw.
/// </summary>
internal sealed class CoverAttempts
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<nint, bool> _covered = new();

    /// <summary>The allocations and windows no buffer could cover.</summary>
    public long Failed => _covered.Count(pair => !pair.Value);

    /// <summary>Whether <paramref name="key"/> was tried before, and whether a buffer covers it since.</summary>
    [HotPath]
    public bool TryGet(nint key, out bool covered)
    {
        return _covered.TryGetValue(key, out covered);
    }

    /// <summary>Whether a buffer covers <paramref name="key"/>: <paramref name="cover"/> runs for its first caller only, the others wait for it.</summary>
    public bool Cover(nint key, Func<bool> cover)
    {
        lock (_gate)
        {
            if (_covered.TryGetValue(key, out bool covered))
            {
                return covered;
            }

            covered = cover();
            _covered[key] = covered;

            return covered;
        }
    }
}
