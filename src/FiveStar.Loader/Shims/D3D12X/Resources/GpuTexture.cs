// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.Xg;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// A desktop texture standing for console memory at <see cref="Address"/>: <see cref="Layout"/> bytes in the console
/// tiling (docs/xg.md). The registry holds one reference on <see cref="Desktop"/>. A GPU-written texture (render
/// target, depth-stencil or UAV) is never filled from memory; any other is refreshed when the bytes changed.
/// </summary>
internal sealed class GpuTexture
{
    public GpuTexture(ulong address, ResourceDescription console, nint desktop, int desktopFormat, int state, bool gpuWritten, in XgSurface layout)
    {
        Address = address;
        Console = console;
        Desktop = desktop;

        DesktopFormat = desktopFormat;
        State = state;
        GpuWritten = gpuWritten;
        Layout = layout;
    }

    /// <summary>The console GPU address of the first byte.</summary>
    public ulong Address { get; }

    /// <summary>The resource desc the game gave (console layout and flags included).</summary>
    public ResourceDescription Console { get; }

    /// <summary>The desktop ID3D12Resource (one reference owned by the registry).</summary>
    public nint Desktop { get; }

    /// <summary>The DXGI format the desktop texture was created with.</summary>
    public int DesktopFormat { get; }

    /// <summary>The D3D12_RESOURCE_STATES the texture rests in between uploads.</summary>
    public int State { get; }

    public bool GpuWritten { get; }

    /// <summary>The console layout of the texture's bytes.</summary>
    public XgSurface Layout { get; }

    /// <summary>Bytes the texture spans in console memory.</summary>
    public ulong Size => Layout.Size;

    /// <summary>Its place among the textures <see cref="GpuTextures"/> registered, counted from 1; 0 for one registered otherwise.</summary>
    public long Order { get; set; }

    /// <summary>Whether the CPU maps the texture's memory, so it is checked for new bytes every frame (<see cref="GpuTextures.Watch"/>).</summary>
    public bool Watched { get; set; }

    /// <summary><see cref="UnmappedSince"/> of a texture whose memory is mapped.</summary>
    public const long Mapped = -1;

    /// <summary>The present at which memory under the texture was unmapped (<see cref="GpuTextureRegistry.Unmapped"/>); <see cref="Mapped"/> while it is mapped.</summary>
    public long UnmappedSince { get; set; } = Mapped;

    /// <summary>The present since which no view record names a view of the texture, while over unmapped memory; <see cref="Mapped"/> otherwise.</summary>
    public long UnreferencedSince { get; set; } = Mapped;

    /// <summary>Whether the registry no longer has the texture (retired) though its lookup array may still hold it (<see cref="TextureRanges"/>).</summary>
    public volatile bool Unregistered;

    /// <summary>Whether memory under the texture is unmapped now.</summary>
    public bool OverUnmapped => UnmappedSince != Mapped;

    /// <summary>
    /// Whether a GPU copy (list slots 85, 86) wrote the desktop texture. Its contents are then on the desktop, not in
    /// the console memory (on the console the copy wrote that memory), so a refresh from memory would undo the copy.
    /// </summary>
    public bool CopiedInto { get; set; }

    /// <summary>The pages mapped to other frames since a GPU copy wrote it (<see cref="CopiedAgain"/>), one bit each; null for none.</summary>
    private ulong[]? _remapped;

    /// <summary>A GPU copy wrote it (<see cref="CopiedInto"/>): no page counts as mapped anew since.</summary>
    public void CopiedAgain()
    {
        lock (_dirtyGate)
        {
            _remapped = null;
            CopiedInto = true;
        }
    }

    /// <summary>
    /// The pages under bytes [<paramref name="start"/>, <paramref name="end"/>) of a texture a GPU copy wrote were mapped
    /// to other frames: true, and no longer copied into, once every page has been since the copy (its memory then holds
    /// none of the copy's bytes, which on the console went into the frames mapped before).
    /// </summary>
    public bool RemappedWhole(ulong start, ulong end)
    {
        if (end <= start || start >= Size)
        {
            return false;
        }

        int first = (int)(start / PageBytes);
        int last = (int)((Math.Min(end, Size) - 1) / PageBytes);

        lock (_dirtyGate)
        {
            if (!CopiedInto)
            {
                return false;
            }

            _remapped ??= new ulong[(Pages + DirtyWordBits - 1) / DirtyWordBits];

            for (int page = first; page <= last; page++)
            {
                _remapped[page / DirtyWordBits] |= 1UL << (page % DirtyWordBits);
            }

            for (int page = 0; page < Pages; page++)
            {
                if ((_remapped[page / DirtyWordBits] & (1UL << (page % DirtyWordBits))) == 0)
                {
                    return false;
                }
            }

            _remapped = null;
            CopiedInto = false;

            return true;
        }
    }

    /// <summary>The content hash of the bytes last uploaded; 0 before the first upload.</summary>
    public ulong UploadedHash { get; set; }

    /// <summary>
    /// The bytes this texture counts against <see cref="GpuTextures.UnmappedViewBudget"/> (made for a view over memory
    /// no page of which was mapped); 0 once a page under it is mapped, or for any other texture.
    /// </summary>
    public long UnmappedCharge;

    /// <summary>
    /// Converted once (refreshed only at reported or guarded writes), or why it is polled (<see cref="TextureConversion"/>
    /// decides every change).
    /// </summary>
    public volatile TextureFillReason Fill = TextureFillReason.Off;

    /// <summary>Whether the self-check found its bytes changed once with nothing reported; a second time makes it polled.</summary>
    public volatile bool Suspect;

    /// <summary>The causes (<see cref="TextureRefreshCauses"/>) that marked its pages since its last refresh.</summary>
    private int _causes;

    /// <summary>The present it was last uploaded at by a partial refresh (<see cref="TextureRefreshCauses"/>); long.MinValue for none.</summary>
    public long UploadedFrame = long.MinValue;

    /// <summary>Fills submitted for it, from the CPU or detiled on the GPU (<see cref="GpuTextureUploader"/>).</summary>
    public int Uploads;

    /// <summary>
    /// The uploader's game-queue fence value of its last copy there (a fill on a game thread, a zero fill; 0 for none): a
    /// later copy on the shared queue waits for it, so the two queues never write it out of order.
    /// </summary>
    public ulong GameCopy;

    /// <summary>The shared queue's fence value of its last copy there (0 for none): a later copy on the game queue waits for it.</summary>
    public ulong SharedCopy;

    /// <summary>The bytes of its fill when it was made, until a refresh uploads it again (<see cref="TextureCreationFills"/>).</summary>
    public long CreationBytes;

    /// <summary>The bytes of that fill in pages all zero.</summary>
    public long CreationZeroBytes;

    /// <summary>The present of that fill.</summary>
    public long CreationFrame;

    /// <summary>The frame checks in a row that found its bytes changed and uploaded them (<see cref="GpuDetiles"/>).</summary>
    public int ChangedChecks;

    /// <summary>The frame checks since it became a stream detiled on the GPU (<see cref="GpuDetiles"/>).</summary>
    public long StreamFrames;

    /// <summary>Notes why its pages were marked.</summary>
    public void MarkCause(int cause)
    {
        Interlocked.Or(ref _causes, cause);
    }

    /// <summary>The causes noted since the last call, cleared.</summary>
    public int TakeCauses()
    {
        return Interlocked.Exchange(ref _causes, 0);
    }

    /// <summary>Whether it is converted once.</summary>
    public bool Converted => Fill == TextureFillReason.Converted;

    /// <summary>Whether pages are marked written and wait for a refresh.</summary>
    public bool HasDirty
    {
        get
        {
            lock (_dirtyGate)
            {
                return _dirty is not null;
            }
        }
    }

    /// <summary>The frame (present count) a slot-70 view last queued the check of the texture's pages; long.MinValue for none.</summary>
    public long ViewCheckedFrame = long.MinValue;

    /// <summary>Pages per word of the written-pages bitmap.</summary>
    private const int DirtyWordBits = 64;

    /// <summary>Held while the texture is refreshed from memory (one refresh at a time).</summary>
    public object RefreshGate { get; } = new();

    /// <summary>The bytes a page of <see cref="PageHashes"/> and <see cref="MarkPages"/> covers (an XMem page).</summary>
    public const ulong PageBytes = 0x10000;

    /// <summary>The content hash of each <see cref="PageBytes"/> page last uploaded; null until a fill recorded them.</summary>
    public ulong[]? PageHashes { get; set; }

    /// <summary>The pages written since the last refresh took them, one bit each; null for none.</summary>
    private ulong[]? _dirty;

    /// <summary>The pages a reported write changed since the last refresh, one bit each (census only); null for none.</summary>
    private ulong[]? _reported;

    private readonly object _dirtyGate = new();

    /// <summary>The number of <see cref="PageBytes"/> pages the texture spans.</summary>
    public int Pages => (int)((Size + PageBytes - 1) / PageBytes);

    /// <summary>Marks the pages under bytes [<paramref name="start"/>, <paramref name="end"/>) of the texture as written.</summary>
    public void MarkPages(ulong start, ulong end)
    {
        if (end <= start || start >= Size)
        {
            return;
        }

        int first = (int)(start / PageBytes);
        int last = (int)((Math.Min(end, Size) - 1) / PageBytes);

        lock (_dirtyGate)
        {
            _dirty ??= new ulong[(Pages + DirtyWordBits - 1) / DirtyWordBits];

            for (int page = first; page <= last; page++)
            {
                _dirty[page / DirtyWordBits] |= 1UL << (page % DirtyWordBits);
            }
        }
    }

    /// <summary>
    /// With the memory census: marks pages a reported write changed (DirectStorage, a page mapped, a CPU-mapped
    /// texture's frame check), so a refresh can tell changes nothing reported (<see cref="TakeReported"/>).
    /// </summary>
    public void MarkReported(ulong start, ulong end)
    {
        if (end <= start || start >= Size)
        {
            return;
        }

        int first = (int)(start / PageBytes);
        int last = (int)((Math.Min(end, Size) - 1) / PageBytes);

        lock (_dirtyGate)
        {
            _reported ??= new ulong[(Pages + DirtyWordBits - 1) / DirtyWordBits];

            for (int page = first; page <= last; page++)
            {
                _reported[page / DirtyWordBits] |= 1UL << (page % DirtyWordBits);
            }
        }
    }

    /// <summary>The reported pages' bits (<see cref="MarkReported"/>), cleared; null when none.</summary>
    public ulong[]? TakeReported()
    {
        lock (_dirtyGate)
        {
            var reported = _reported;
            _reported = null;

            return reported;
        }
    }

    /// <summary>
    /// Whether a reported write marked page <paramref name="page"/> since the last <see cref="TakeReported"/>: one that
    /// came while a refresh read the page (one boot's census counted those as unreported).
    /// </summary>
    public bool ReportedNow(int page)
    {
        lock (_dirtyGate)
        {
            return IsSet(_reported, page);
        }
    }

    /// <summary>Whether page <paramref name="page"/>'s bit is set in <paramref name="bits"/> (null: none is).</summary>
    public static bool IsSet(ulong[]? bits, int page)
    {
        return bits is not null && (bits[page / DirtyWordBits] & (1UL << (page % DirtyWordBits))) != 0;
    }

    /// <summary>The written pages' bits, cleared; null when none was written.</summary>
    public ulong[]? TakeDirty()
    {
        lock (_dirtyGate)
        {
            var dirty = _dirty;
            _dirty = null;

            return dirty;
        }
    }

    public bool Contains(ulong address)
    {
        return address - Address < Size;
    }

    /// <summary>Whether the game's desc describes this texture (same address, extent, format and mips; the layout field differs between slots).</summary>
    public bool Matches(ulong address, in ResourceDescription description)
    {
        return SameExtent(address, description) && description.Format == Console.Format;
    }

    /// <summary>Whether the game's desc has this texture's address, dimension, size and mips, whatever its format.</summary>
    public bool SameExtent(ulong address, in ResourceDescription description)
    {
        return address == Address && description.Dimension == Console.Dimension && description.Width == Console.Width
            && description.Height == Console.Height && description.DepthOrArraySize == Console.DepthOrArraySize
            && description.MipLevels == Console.MipLevels;
    }
}
