// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims;

/// <summary>
/// <c>--bar-pool-pieces</c>: a piece of a game placeholder the game reserves for GPU-writable pages the CPU writes and
/// does not read back (the GPU pool's 100 MiB 0x2004 piece and its 47 MiB 0x2404 one) is a GPU upload heap mapped at
/// the piece's address, as the graphics heap is (<see cref="D3D12X.BarHeapMemory"/>). The CPU and the GPU then reach
/// its pages in video memory.
/// <para>
/// A page there is not a view of its frame's section: the heap holds the bytes of the frame mapped there (bound), copied
/// in at the mapping. Unmapping or remapping the page copies them back to the section page first, so the frame keeps
/// its bytes; a freed frame is only unbound. A bound frame mapped a second time elsewhere gets a copy there, and from
/// then on the two places no longer share writes (counted, never seen in a boot). Without room in the GPU's local
/// budget, or when the heap cannot be made at the piece's address, the piece stays system memory as before.
/// </para>
/// <para>
/// GPU read-only pieces stay out: the GPU pool's 27 MiB 0x8404 piece holds the table records the descriptor mirror reads
/// on the CPU, which through the BAR runs at about 50 MB/s. The game's only CPU access to the 0x2004 piece the census
/// saw is a cache-line write-back (CLWB at 0x144e4b680), no read of GPU results. A steered heap needs
/// <see cref="MinimumBytes"/>.
/// </para>
/// </summary>
internal sealed unsafe class XMemBarPages
{
    /// <summary>Pieces under this stay system memory (<see cref="D3D12X.BarHeapMemory.MinimumBytes"/>).</summary>
    public const ulong MinimumBytes = D3D12X.BarHeapMemory.MinimumBytes;

    private const ulong PageSize = XMemPageStore.PageSize;
    private const uint StandardProtectionMask = 0xFF;

    private readonly ConcurrentDictionary<ulong, nint> _bound = new();
    private readonly XMemPageStore _pages;
    private readonly XMemReservationTable _reservations;
    private readonly nint _process;
    private readonly LoaderLog _log;
    private long _copiedBack;
    private long _diverged;

    public XMemBarPages(XMemPageStore pages, XMemReservationTable reservations, nint process, LoaderLog log)
    {
        _pages = pages;
        _reservations = reservations;
        _process = process;
        _log = log;
    }

    /// <summary>Whether such pieces live in video memory (<c>--bar-pool-pieces</c>).</summary>
    public static bool Enabled { get; set; }

    /// <summary>Makes a GPU upload heap of (bytes) at (address): its CPU mapping (the address when it landed there) and the heap; set by the D3D12 shim.</summary>
    public Func<nint, ulong, (nint Mapped, nint Heap)>? Heaps { get; set; }

    /// <summary>Pages copied back to their frame's section at an unmap or remap.</summary>
    public long CopiedBack => Interlocked.Read(ref _copiedBack);

    /// <summary>Bound frames mapped a second time elsewhere: the two places no longer share writes.</summary>
    public long Diverged => Interlocked.Read(ref _diverged);

    /// <summary>Frames whose bytes live in video memory now.</summary>
    public int Bound => _bound.Count;

    /// <summary>Whether a placeholder piece the game reserves with these attributes goes to video memory: read-write for the CPU and the GPU, large enough to steer.</summary>
    public bool Wants(nuint size, uint allocationType, uint protect)
    {
        return Enabled && Heaps is not null && (ulong)size >= MinimumBytes
            && (protect & StandardProtectionMask) == Win32Constants.PageReadWrite
            && GraphicsAllocations.Classify(allocationType, protect) == GraphicsAccess.ReadWrite;
    }

    /// <summary>
    /// The game's placeholder piece at <paramref name="address"/> made a GPU upload heap there: its chunk, or null when it
    /// stays a placeholder (no heap, or the heap landed elsewhere).
    /// </summary>
    public XMemPageChunk? Reserve(nint address, nuint size)
    {
        if (!Free(address, size))
        {
            return null;
        }

        var (mapped, heap) = Heaps!(address, size);

        if (mapped != address)
        {
            Placeholder(address, size);

            return null;
        }

        _log.Info($"  [xmem] --bar-pool-pieces: the piece at 0x{address:x} (0x{size:x} bytes) lives in video memory (a GPU upload heap mapped there)");

        return new XMemPageChunk(heap, address, 0, (ulong)size / PageSize, heap);
    }

    /// <summary>Frees the game's placeholder piece at <paramref name="address"/>, split off exactly first (fails, harmlessly, when the game already did).</summary>
    private bool Free(nint address, nuint size)
    {
        _ = Kernel32.VirtualFree(address, size, Win32Constants.MemRelease | MemoryConstants.MemPreservePlaceholder);

        if (Kernel32.VirtualFree(address, 0, Win32Constants.MemRelease) != 0)
        {
            return true;
        }

        _log.Warn($"[xmem] --bar-pool-pieces: the placeholder at 0x{address:x} could not be freed: system memory instead");

        return false;
    }

    /// <summary>The piece's placeholder again, after the heap failed.</summary>
    private void Placeholder(nint address, nuint size)
    {
        const uint placeholder = Win32Constants.MemReserve | MemoryConstants.MemReservePlaceholder;

        if (KernelBase.VirtualAlloc2(_process, address, size, placeholder, Win32Constants.PageNoAccess, null, 0) != address)
        {
            _log.Error($"[xmem] --bar-pool-pieces: the placeholder at 0x{address:x} could not be made again: pages mapped there fail");
        }
    }

    /// <summary>
    /// Maps <paramref name="frame"/> (0 unmaps) at the page of <paramref name="address"/> in <paramref name="reservation"/>,
    /// a range in video memory: the frame there before is copied back to its section, the new one copied in.
    /// </summary>
    public bool Map(XMemReservation reservation, nint address, ulong frame)
    {
        nint page = (nint)((ulong)address & ~(PageSize - 1));
        ulong previous = reservation.FrameAt(page);

        if (previous == frame)
        {
            return true;
        }

        if (previous != 0 && _bound.TryRemove(new KeyValuePair<ulong, nint>(previous, page)))
        {
            CopyBack(previous, page);
        }

        if (frame == 0)
        {
            reservation.SetFrame(page, 0);

            return true;
        }

        return Bind(reservation, page, frame);
    }

    /// <summary>A frame about to be mapped as a view elsewhere: when bound, its section page gets the bytes it has now.</summary>
    public void BeforeView(ulong frame)
    {
        if (!_bound.TryGetValue(frame, out nint page))
        {
            return;
        }

        CopyBack(frame, page);

        if (Interlocked.Increment(ref _diverged) == 1)
        {
            _log.Warn($"[xmem] --bar-pool-pieces: frame 0x{frame:x} in video memory at 0x{page:x} is mapped a second time: the two mappings no longer share writes");
        }
    }

    /// <summary>The page in video memory that holds <paramref name="frame"/>'s bytes; false when it is not bound.</summary>
    public bool TryFind(ulong frame, out nint page)
    {
        return _bound.TryGetValue(frame, out page);
    }

    /// <summary>Frames the game frees: unbound (the store zeroes their section pages).</summary>
    public void Freed(ulong count, ulong* frames)
    {
        if (_bound.IsEmpty || frames == null)
        {
            return;
        }

        for (ulong i = 0; i < count; i++)
        {
            _bound.TryRemove(frames[i], out _);
        }
    }

    private bool Bind(XMemReservation reservation, nint page, ulong frame)
    {
        // A frame bound at another page of video memory: that page's bytes go back first; it reads as unmapped from now.
        if (_bound.TryRemove(frame, out nint other))
        {
            CopyBack(frame, other);
            _reservations.Find(other)?.SetFrame(other, 0);
        }

        if (!_pages.TryLocate(frame, page, reservation.Origin, out var chunk, out ulong offset))
        {
            return false;
        }

        Buffer.MemoryCopy((void*)(chunk.Window + (nint)offset), (void*)page, PageSize, PageSize);
        _bound[frame] = page;
        reservation.SetFrame(page, frame);

        return true;
    }

    private void CopyBack(ulong frame, nint page)
    {
        if (!_pages.TryLocate(frame, out var chunk, out ulong offset))
        {
            return;
        }

        D3D12X.WriteCombinedReads.Copy((byte*)page, (byte*)(chunk.Window + (nint)offset), PageSize);
        Interlocked.Increment(ref _copiedBack);
    }
}
