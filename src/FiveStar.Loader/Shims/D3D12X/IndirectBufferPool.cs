// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// Device-local buffers of one use (the clamp's scratch, the gather buffer, the mesh launch budget) that belong to a
/// recording. A list that is reset while its last recording still runs does not write that recording's buffer again:
/// it hands the buffer here with the fence value of the recording's last submission and takes another, and a buffer
/// is handed out again only once that fence has passed. Before, the list started the same buffer over at its Reset,
/// so a new recording submitted to another queue wrote what the last run still read, and submissions had to wait for
/// the last run to keep the two apart (<see cref="ListSubmissions"/>).
/// </summary>
internal sealed class IndirectBufferPool
{
    private readonly List<IndirectBuffer> _buffers = [];
    private readonly object _gate = new();
    private long _retired;
    private long _reused;

    /// <summary>The clamp's scratch buffers (<see cref="ListIndirectScratch.Buffer"/>).</summary>
    public static IndirectBufferPool Scratch { get; } = new();

    /// <summary>The gather buffers (<see cref="GatherBatch.Buffer"/>).</summary>
    public static IndirectBufferPool Gather { get; } = new();

    /// <summary>The mesh launch budgets (<see cref="ListIndirectScratch.LaunchBudget"/>).</summary>
    public static IndirectBufferPool Launch { get; } = new();

    /// <summary>"R buffers left to their running recording, U of them used again after its fence" over the three pools.</summary>
    public static string Summary => $"indirect buffers: {Scratch.Retired + Gather.Retired + Launch.Retired} left to a recording still running at its list's Reset, {Scratch.Reused + Gather.Reused + Launch.Reused} taken again after its fence";

    /// <summary>Buffers handed in so far.</summary>
    public long Retired => Interlocked.Read(ref _retired);

    /// <summary>Buffers handed out again so far.</summary>
    public long Reused => Interlocked.Read(ref _reused);

    /// <summary>
    /// Whether a list reset now must leave its buffers to its last recording: that recording was submitted
    /// (<paramref name="submission"/>) and its last submission has not passed its queue's fence.
    /// </summary>
    public static unsafe bool StillRuns(ListSubmission* submission)
    {
        return submission->Fence != 0 && submission->ResetSince == 0 && !SubmissionFences.Passed(submission->Fence, submission->Value);
    }

    /// <summary><paramref name="buffer"/> of <paramref name="bytes"/> is read until <paramref name="fence"/> reaches <paramref name="value"/>.</summary>
    public void Retire(nint buffer, ulong bytes, nint fence, ulong value)
    {
        if (buffer == 0)
        {
            return;
        }

        lock (_gate)
        {
            _buffers.Add(new IndirectBuffer(buffer, bytes, fence, value));
            _retired++;
        }
    }

    /// <summary>A buffer of at least <paramref name="bytes"/> no recording reads any more, with its size; 0 for none.</summary>
    public nint Take(ulong bytes, out ulong size)
    {
        lock (_gate)
        {
            for (int i = 0; i < _buffers.Count; i++)
            {
                var buffer = _buffers[i];

                if (buffer.Bytes >= bytes && SubmissionFences.Passed(buffer.Fence, buffer.Value))
                {
                    _buffers.RemoveAt(i);
                    _reused++;
                    size = buffer.Bytes;

                    return buffer.Buffer;
                }
            }
        }

        size = 0;

        return 0;
    }
}
