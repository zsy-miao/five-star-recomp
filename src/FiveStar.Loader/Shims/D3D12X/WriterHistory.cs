// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The last bottom-of-pipe writes recorded to one address (<see cref="MemoryWaitWriters"/>), newest last. The game
/// records the next frame's write while the last one is still on a queue, so the last recorded writer alone does not
/// say whether the value a wait needs is on its way.
/// </summary>
internal sealed class WriterHistory
{
    /// <summary>Writes remembered per address: the frames in flight and the one being recorded.</summary>
    public const int Capacity = 4;

    private readonly WriterEntry[] _entries = new WriterEntry[Capacity];
    private long _added;

    /// <summary>
    /// <paramref name="list"/> recorded a write at <paramref name="at"/> (a Stopwatch timestamp); it was last submitted
    /// at <paramref name="listSubmittedAt"/>. An earlier write of the same list is another recording of it: submitted
    /// if the list was submitted since, else replaced by this one before it ran, and forgotten.
    /// </summary>
    public void Add(nint list, long at, ulong value, int bytes, long listSubmittedAt)
    {
        lock (_entries)
        {
            for (int i = 0; i < Capacity; i++)
            {
                ref var entry = ref _entries[i];

                if (entry.List != list || entry.Submitted)
                {
                    continue;
                }

                if (listSubmittedAt >= entry.At)
                {
                    entry.Submitted = true;
                }
                else
                {
                    entry = default;
                }
            }

            _entries[_added % Capacity] = new WriterEntry { List = list, At = at, Value = value, Bytes = bytes };
            _added++;
        }
    }

    /// <summary>
    /// <paramref name="list"/>, last submitted at <paramref name="listSubmittedAt"/>, ran as the submission that ends
    /// at <paramref name="value"/> of <paramref name="fence"/>: its writes recorded before that are on that queue.
    /// </summary>
    public void Ran(nint list, long listSubmittedAt, nint fence, ulong value, bool waits)
    {
        lock (_entries)
        {
            for (int i = 0; i < Capacity; i++)
            {
                ref var entry = ref _entries[i];

                if (entry.List == list && entry.Fence == 0 && entry.At <= listSubmittedAt)
                {
                    entry.Submitted = true;
                    entry.Fence = fence;
                    entry.FenceValue = value;
                    entry.Waits = waits;
                }
            }
        }
    }

    /// <summary>The newest write; false when none was recorded.</summary>
    public bool Last(out WriterEntry entry)
    {
        lock (_entries)
        {
            entry = default;

            if (_added == 0)
            {
                return false;
            }

            entry = _entries[(_added - 1) % Capacity];

            return entry.List != 0;
        }
    }

    /// <summary>A copy of the remembered writes, oldest first.</summary>
    public WriterEntry[] Entries()
    {
        lock (_entries)
        {
            var entries = new List<WriterEntry>(Capacity);

            for (long i = Math.Max(0, _added - Capacity); i < _added; i++)
            {
                var entry = _entries[i % Capacity];

                if (entry.List != 0)
                {
                    entries.Add(entry);
                }
            }

            return [.. entries];
        }
    }
}
