// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using Vortice.Direct3D12;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// One upload's list, allocator and upload buffer, the texture its copy writes, and the fence value it signals
/// (<see cref="GpuTextureUploader"/>).
/// </summary>
internal sealed unsafe class UploadSlot : IDisposable
{
    public UploadSlot(ID3D12Device device, UploadSlotKind kind, int index)
    {
        Kind = kind;
        Index = index;
        Allocator = device.CreateCommandAllocator(CommandListType.Direct);
        List = device.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, Allocator, null);
    }

    public UploadSlotKind Kind { get; }

    /// <summary>Its place in the shared ring (<see cref="UploadSlotKind.Shared"/>); 0 for a pooled slot.</summary>
    public int Index { get; }

    public ID3D12CommandAllocator Allocator { get; }

    public ID3D12GraphicsCommandList List { get; }

    public ID3D12Resource? Staging { get; set; }

    public byte* Data { get; set; }

    public ulong Size { get; set; }

    public ulong Fence { get; set; }

    /// <summary>Whether a fill holds the slot (waiting for its previous copy, detiling into it, recording it outside the lock); no other fill takes it then.</summary>
    public bool Busy { get; set; }

    /// <summary>Whether the fill holding the slot is waiting for its previous copy (a failed wait leaves the slot as it was).</summary>
    public bool Waiting { get; set; }

    /// <summary>Signalled when the slot's previous copy finished: the fill waiting on it has its own event.</summary>
    public AutoResetEvent Completed { get; } = new(false);

    /// <summary>The texture the last upload wrote, referenced until its copy finished.</summary>
    public ID3D12Resource? Target { get; set; }

    /// <summary>The scratch buffer in video memory a GPU detile writes; null before the first.</summary>
    public ID3D12Resource? Scratch { get; set; }

    public ulong ScratchSize { get; set; }

    /// <summary>The game-memory buffers the last GPU detile read, one reference each until its copy finished.</summary>
    public List<nint> Sources { get; } = [];

    /// <summary>After the slot's upload finished: lets its texture and the buffers it read go.</summary>
    public void Finish()
    {
        Target?.Dispose();
        Target = null;

        foreach (nint source in Sources)
        {
            Native.ComObject.Release(source);
        }

        Sources.Clear();
    }

    /// <summary>
    /// After the slot's upload finished, under the uploader's lock: its texture and the buffers it read move to
    /// <paramref name="targets"/> and <paramref name="sources"/>, for the caller to let go outside the lock.
    /// </summary>
    public void Detach(List<ID3D12Resource> targets, List<nint> sources)
    {
        if (Target is not null)
        {
            targets.Add(Target);
            Target = null;
        }

        if (Sources.Count > 0)
        {
            sources.AddRange(Sources);
            Sources.Clear();
        }
    }

    public void Dispose()
    {
        Finish();
        List.Dispose();
        Allocator.Dispose();
        Staging?.Dispose();
        Scratch?.Dispose();
        Completed.Dispose();
    }
}
