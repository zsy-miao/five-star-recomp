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
    /// <paramref name="list"/> recorded a write at <paramref name="at"/> (a Stopwatch timestamp) in its
    /// <paramref name="recording"/>; it was last submitted at <paramref name="listSubmittedAt"/>. A write of an earlier
    /// recording of the same list was submitted if the list was submitted since, else that recording was replaced
    /// before it ran, and the write is forgotten.
    /// </summary>
    public void Add(nint list, long at, ulong value, int bytes, long listSubmittedAt, int recording, int segment = 0)
    {
        lock (_entries)
        {
            for (int i = 0; i < Capacity; i++)
            {
                ref var entry = ref _entries[i];

                if (entry.List != list || entry.Submitted || entry.Recording == recording)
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

            _entries[_added % Capacity] = new WriterEntry { List = list, At = at, Value = value, Bytes = bytes, Recording = recording, Segment = segment };
            _added++;
        }
    }

    /// <summary>
    /// <paramref name="list"/>, last submitted at <paramref name="listSubmittedAt"/>, ran: the writes it recorded
    /// before that, in <paramref name="segment"/> (any when negative), and not stamped yet take <paramref name="run"/>'s
    /// fences.
    /// </summary>
    public void Ran(nint list, long listSubmittedAt, int segment, in WriterEntry run)
    {
        lock (_entries)
        {
            for (int i = 0; i < Capacity; i++)
            {
                ref var entry = ref _entries[i];

                if (entry.List != list || entry.Fence != 0 || entry.At > listSubmittedAt || (segment >= 0 && entry.Segment != segment))
                {
                    continue;
                }

                entry.Submitted = true;
                entry.Fence = run.Fence;
                entry.FenceValue = run.FenceValue;
                entry.QueueFence = run.QueueFence;
                entry.QueueValue = run.QueueValue;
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
