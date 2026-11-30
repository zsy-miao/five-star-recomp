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
    /// <paramref name="recording"/>. A write of an earlier recording of the same list that was never submitted
    /// belongs to a recording replaced before it ran, and is forgotten.
    /// </summary>
    public void Add(nint list, long at, ulong value, int bytes, int recording, int segment = 0)
    {
        lock (_entries)
        {
            for (int i = 0; i < Capacity; i++)
            {
                ref var entry = ref _entries[i];

                if (entry.List == list && !entry.Submitted && entry.Recording != recording)
                {
                    entry = default;
                }
            }

            _entries[_added % Capacity] = new WriterEntry { List = list, At = at, Value = value, Bytes = bytes, Recording = recording, Segment = segment };
            _added++;
        }
    }

    /// <summary>
    /// <paramref name="list"/> is being submitted to queue <paramref name="queue"/> by <paramref name="thread"/>:
    /// the writes of its <paramref name="recording"/> are on their way.
    /// </summary>
    public void Submitted(nint list, int recording, int queue, int thread)
    {
        lock (_entries)
        {
            for (int i = 0; i < Capacity; i++)
            {
                ref var entry = ref _entries[i];

                if (entry.List == list && entry.Recording == recording && !entry.Submitted)
                {
                    entry.Submitted = true;
                    entry.Queue = queue;
                    entry.Thread = thread;
                }
            }
        }
    }

    /// <summary>
    /// <paramref name="list"/> ran: the submitted writes of its <paramref name="recording"/> in
    /// <paramref name="segment"/> (any when negative) that are not stamped yet take <paramref name="run"/>'s fences.
    /// A write of an earlier recording that was never stamped stays so: this submission does not run it.
    /// </summary>
    public void Ran(nint list, int recording, int segment, in WriterEntry run)
    {
        lock (_entries)
        {
            for (int i = 0; i < Capacity; i++)
            {
                ref var entry = ref _entries[i];

                if (entry.List != list || entry.Recording != recording || !entry.Submitted || entry.Fence != 0 || (segment >= 0 && entry.Segment != segment))
                {
                    continue;
                }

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
