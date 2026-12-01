// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims;

/// <summary>
/// <c>--plain-video-pages</c>: a range the game reserves anew for write-combined, GPU-writable pages (its 1.6 GiB one,
/// which holds what its compute passes write: skinned vertices, tile lists, the matrix products) has a second home in
/// plain video memory, a default heap of the range's size with no CPU mapping. A frame mapped into the range is bound to
/// the heap page at that offset, and from then on the GPU reaches the frame there wherever it is mapped
/// (<see cref="XMemPhysicalMemory.TryLocate"/>: the address map and the buffers placed over it): the game maps such
/// frames a second time at other addresses of the range and places buffers there, which must read what was written
/// through the first. The CPU keeps its views of the frame's section, which the memory census never saw the game or
/// the loader touch.
/// <para>
/// A frame's bytes are copied in when it is bound (not when the heap page is new and the frame all zeros, as a new heap
/// is) and back to its section when the range's page is unmapped or remapped; a page-list write into a bound frame is
/// copied in after it. The copies run on the GPU and are waited for. CPU reads of ours that reach a bound frame
/// through the store's view are counted: they see the section, without what the GPU wrote since. Without room in the
/// GPU's local budget the range stays system memory as before.
/// </para>
/// <para>
/// Where the console's CPU would read what the GPU wrote, the CPU here reads the frame's section. So every view the game
/// has of a bound frame is guarded (PAGE_GUARD, <see cref="Guarded"/>): the first touch of each 4 KiB page is noted by
/// the census guards' code (<see cref="Memory.CensusGuards"/>) and the thread goes on; the drain counts it and warns
/// with the address, read or write, and the instruction, the game's or ours. The touch itself still reads or writes the
/// section.
/// </para>
/// </summary>
internal sealed unsafe class XMemPlainPages
{
    /// <summary>Ranges under this stay system memory.</summary>
    public const ulong MinimumBytes = 32UL << 20;

    private const ulong PageSize = XMemPageStore.PageSize;
    private const uint StandardProtectionMask = 0xFF;

    /// <summary>PAGE_WRITECOMBINE (winnt.h).</summary>
    private const uint WriteCombine = 0x400;

    /// <summary>Page state bits: a frame was bound there once; a GPU-writable buffer was placed over it.</summary>
    private const byte Used = 1;
    private const byte UnderBuffer = 2;

    /// <summary>CPU reads logged in full.</summary>
    private const long LoggedReads = 8;

    /// <summary>CPU touches of guarded views logged in full.</summary>
    private const long LoggedTouches = 8;

    private const int MebibyteShift = 20;

    private readonly ConcurrentDictionary<ulong, PlainPage> _bound = new();
    private readonly ConcurrentDictionary<nint, PlainRange> _ranges = new();
    private readonly XMemPageStore _pages;
    private readonly LoaderLog _log;
    private readonly object _guardGate = new();
    private ulong _guardLow = ulong.MaxValue;
    private ulong _guardHigh;
    private uint _ringSeen;
    private long _guards;
    private long _guardsRefused;
    private long _touches;
    private long _gameTouches;
    private long _touchWrites;
    private long _staleTouches;
    private long _touchesLost;
    private long _zero;
    private long _copiedIn;
    private long _copiedBack;
    private long _failed;
    private long _elsewhere;
    private long _boundLate;
    private long _written;
    private long _cpuReads;
    private long _cpuReadsUnderBuffers;

    /// <summary>Set at the first binding: before it no lookup touches the table.</summary>
    private volatile bool _any;

    public XMemPlainPages(XMemPageStore pages, LoaderLog log)
    {
        _pages = pages;
        _log = log;
    }

    /// <summary>Whether such ranges live in plain video memory (<c>--plain-video-pages</c>).</summary>
    public static bool Enabled { get; set; }

    /// <summary>
    /// <c>--plain-video-pages-part</c>, a measurement: only this part of each such range (offset and bytes, whole pages)
    /// has the plain home, the rest stays system memory; 0 bytes for the whole range.
    /// </summary>
    public static (ulong Offset, ulong Bytes) Part { get; set; }

    /// <summary>
    /// Whether the game's views of bound frames are guarded so the CPU's touches are counted (set before the fault
    /// reporter installs, with <see cref="Memory.CensusGuards.Enabled"/>; off while the memory census owns the guards).
    /// </summary>
    public static bool Guarded { get; set; }

    /// <summary>Whether an instruction address is the game's (a touch from anywhere else is ours). Set by the host.</summary>
    public Func<ulong, bool>? IsGame { get; set; }

    /// <summary>The frame mapped at an address now (0 for none), to tell a touch of a frame still bound. Set by the page mapper.</summary>
    public Func<nint, ulong> FrameAt { get; set; } = static _ => 0;

    /// <summary>CPU touches of guarded views of bound frames: the first access to each 4 KiB page per guard.</summary>
    public long CpuTouches
    {
        get
        {
            DrainTouches();

            return Interlocked.Read(ref _touches);
        }
    }

    /// <summary>Makes a default heap of so many bytes; 0 when the device cannot (logged there). Set by the D3D12 shim.</summary>
    public Func<ulong, nint>? Heaps { get; set; }

    /// <summary>Copies bytes between a heap page and a frame's section page on the GPU and waits; false when it could not. Set by the D3D12 shim.</summary>
    public Func<XMemPlainCopy, bool>? Copies { get; set; }

    /// <summary>Called with a frame whose home changed while it is mapped at other addresses too, so those follow it. Set by the page mapper.</summary>
    public Action<ulong>? HomeChanged { get; set; }

    /// <summary>Whether a frame is mapped at more than one address now. Set by the page mapper.</summary>
    public Func<ulong, bool> MappedTwice { get; set; } = static _ => false;

    /// <summary>Frames whose bytes the GPU reaches in plain video memory now.</summary>
    public int Bound => _bound.Count;

    /// <summary>Pages copied back to their frame's section (the range's page unmapped or remapped).</summary>
    public long CopiedBack => Interlocked.Read(ref _copiedBack);

    /// <summary>Frames copied in when bound.</summary>
    public long CopiedIn => Interlocked.Read(ref _copiedIn);

    /// <summary>Frames bound without a copy: all zeros into a new heap page.</summary>
    public long BoundZero => Interlocked.Read(ref _zero);

    /// <summary>Mappings of a bound frame at another address: the GPU reaches the frame in the heap there too.</summary>
    public long MappedElsewhere => Interlocked.Read(ref _elsewhere);

    /// <summary>Frames bound while already mapped elsewhere: buffers placed there before keep the section.</summary>
    public long BoundLate => Interlocked.Read(ref _boundLate);

    /// <summary>CPU reads of the loader's that reached a frame in plain video memory.</summary>
    public long CpuReads => Interlocked.Read(ref _cpuReads);

    /// <summary>Those of <see cref="CpuReads"/> under a GPU-writable buffer: they miss what the GPU wrote.</summary>
    public long CpuReadsUnderBuffers => Interlocked.Read(ref _cpuReadsUnderBuffers);

    /// <summary>"; plain video pages: ..." for the sample line; empty when no range lives there.</summary>
    public string Summary
    {
        get
        {
            if (_ranges.IsEmpty)
            {
                return string.Empty;
            }

            long bytes = _ranges.Values.Sum(range => (long)range.Chunk.Pages) * (long)PageSize;
            string guards = string.Empty;

            if (Guarded)
            {
                guards = $", {CpuTouches} CPU touches of guarded views ({Interlocked.Read(ref _gameTouches)} by the game, {Interlocked.Read(ref _touchWrites)} writes, {Interlocked.Read(ref _staleTouches)} of frames no longer bound, {Interlocked.Read(ref _touchesLost)} lost; {Interlocked.Read(ref _guards)} views guarded, {Interlocked.Read(ref _guardsRefused)} refused)";
            }

            return $"; plain video pages: {bytes >> MebibyteShift} MiB heap, {Bound} frames bound ({BoundZero} without a copy, {CopiedIn} copied in, {CopiedBack} copied back, {Interlocked.Read(ref _failed)} copies failed), {MappedElsewhere} mappings of them elsewhere, {BoundLate} bound while mapped elsewhere, {Interlocked.Read(ref _written)} page-list writes, {CpuReads} CPU reads of ours ({CpuReadsUnderBuffers} under GPU-writable buffers){guards}";
        }
    }

    /// <summary>
    /// Guards the CPU's view at <paramref name="page"/> (a 64 KiB page with <paramref name="protection"/>) of a bound
    /// frame: the guard code's range grows to take it in first, so a touch is never passed on as a fault.
    /// </summary>
    public void Guard(nint page, uint protection)
    {
        if (!Guarded)
        {
            return;
        }

        lock (_guardGate)
        {
            // Low first, then high: the range only grows, so a touch of a page guarded before is always inside it.
            _guardLow = Math.Min(_guardLow, (ulong)page);
            _guardHigh = Math.Max(_guardHigh, (ulong)page + PageSize);
            Memory.CensusGuards.SetRange(_guardLow, _guardHigh);
        }

        // A texture write guard may hold the page read-only (--texture-convert-once): the guard goes on top of it, so a
        // write still reaches that guard after this one.
        MemoryBasicInformation info;

        if (Kernel32.VirtualQueryEx(Kernel32.GetCurrentProcess(), page, &info, (nuint)sizeof(MemoryBasicInformation)) != 0 && info.Protect == Win32Constants.PageReadOnly)
        {
            protection = Win32Constants.PageReadOnly;
        }

        uint old;

        if (Kernel32.VirtualProtect(page, (nuint)PageSize, protection | Win32Constants.PageGuard, &old) == 0)
        {
            Interlocked.Increment(ref _guardsRefused);

            return;
        }

        Interlocked.Increment(ref _guards);
    }

    /// <summary>Counts the touches the guard code noted since the last drain, the first ones logged.</summary>
    public void DrainTouches()
    {
        if (!Guarded)
        {
            return;
        }

        lock (_guardGate)
        {
            _ = Memory.CensusGuards.ReadRing(ref _ringSeen, out uint lost, Touched);
            Interlocked.Add(ref _touchesLost, lost);
        }
    }

    private void Touched(ulong address, bool write, ulong rip)
    {
        if (!_bound.ContainsKey(FrameAt((nint)address)))
        {
            Interlocked.Increment(ref _staleTouches);

            return;
        }

        long touches = Interlocked.Increment(ref _touches);
        bool game = IsGame?.Invoke(rip) == true;
        string who = "ours";
        string access = "read: it sees the frame's section, without what the GPU wrote there";

        if (game)
        {
            Interlocked.Increment(ref _gameTouches);
            who = "the game's";
        }

        if (write)
        {
            Interlocked.Increment(ref _touchWrites);
            access = "write: it lands in the frame's section, which the GPU does not read";
        }

        if (touches <= LoggedTouches)
        {
            _log.Warn($"[xmem] --plain-video-pages: CPU touch {touches} of a page whose GPU home is plain video memory, at 0x{address:x} by an instruction of {who} at 0x{rip:x}, a {access}");
        }
    }

    /// <summary>Whether a range the game reserves anew with these attributes goes to plain video memory: CPU write-combined, GPU read-write, large enough.</summary>
    public bool Wants(nuint size, uint allocationType, uint protect)
    {
        return Enabled && Heaps is not null && Copies is not null && (ulong)size >= MinimumBytes && (ulong)size % PageSize == 0
            && (allocationType & MemoryConstants.MemReplacePlaceholder) == 0
            && (protect & StandardProtectionMask) == Win32Constants.PageReadWrite && (protect & WriteCombine) != 0
            && GraphicsAllocations.Classify(allocationType, protect) == GraphicsAccess.ReadWrite;
    }

    /// <summary>
    /// The default heap for the range reserved at <paramref name="address"/> (or for its <see cref="Part"/>), as its chunk,
    /// and the address of the heap's first byte; null when there is none (system memory then).
    /// </summary>
    public XMemPageChunk? Reserve(nint address, nuint size, out nint first)
    {
        ulong bytes = size;
        first = address;

        if (Part.Bytes != 0 && Part.Offset % PageSize == 0 && Part.Bytes % PageSize == 0 && Part.Offset + Part.Bytes <= size)
        {
            bytes = Part.Bytes;
            first = address + (nint)Part.Offset;
        }

        nint heap = Heaps!(bytes);

        if (heap == 0)
        {
            return null;
        }

        var chunk = new XMemPageChunk(heap, 0, 0, bytes / PageSize, heap);
        _ranges[address] = new PlainRange(first, chunk, new byte[bytes / PageSize]);
        _log.Info($"  [xmem] --plain-video-pages: 0x{bytes:x} bytes at 0x{first:x} of the range at 0x{address:x} (0x{size:x} bytes) have their GPU home in plain video memory (a default heap)");

        return chunk;
    }

    /// <summary>The heap and the page offset in it that hold <paramref name="frame"/>'s bytes for the GPU; false when the frame is not bound.</summary>
    [HotPath]
    public bool TryFind(ulong frame, out XMemPageChunk chunk, out ulong offset)
    {
        if (_any && _bound.TryGetValue(frame, out var page))
        {
            chunk = page.Chunk;
            offset = page.Offset;

            return true;
        }

        chunk = null!;
        offset = 0;

        return false;
    }

    /// <summary>
    /// The frame at a page of <paramref name="reservation"/>, a range with a plain home, changed from
    /// <paramref name="previous"/> to <paramref name="frame"/> (0 for none). In the part with the home the old frame's
    /// bytes go back to its section and the new one's come in; elsewhere a bound frame is only counted.
    /// </summary>
    public void Changed(XMemReservation reservation, nint address, ulong previous, ulong frame)
    {
        if (!_ranges.TryGetValue(reservation.Address, out var range))
        {
            return;
        }

        nint page = (nint)((ulong)address & ~(PageSize - 1));
        ulong offset = (ulong)(page - range.First);

        if (offset >= range.Chunk.Pages * PageSize)
        {
            MappedAgain(frame);

            return;
        }

        if (previous != 0 && _bound.TryGetValue(previous, out var old) && ReferenceEquals(old.Chunk, range.Chunk) && old.Offset == offset)
        {
            Unbind(previous, old);
        }

        // A frame bound already (the game maps it a second time inside the range) keeps its first heap page.
        if (frame != 0 && _bound.ContainsKey(frame))
        {
            Interlocked.Increment(ref _elsewhere);
        }
        else if (frame != 0)
        {
            Bind(range, offset, frame);
        }
    }

    /// <summary>A frame is mapped outside the parts with a plain home: counted when it is bound (the GPU reaches it in its heap there too).</summary>
    public void MappedAgain(ulong frame)
    {
        if (frame != 0 && _any && _bound.ContainsKey(frame))
        {
            Interlocked.Increment(ref _elsewhere);
        }
    }

    /// <summary>Frames the game frees: unbound (the store zeroes their section pages; the heap page is copied over at its next binding).</summary>
    public void Freed(ulong count, ulong* frames)
    {
        if (!_any || frames == null)
        {
            return;
        }

        for (ulong i = 0; i < count; i++)
        {
            _bound.TryRemove(frames[i], out _);
        }
    }

    /// <summary>A page-list write put <paramref name="length"/> bytes into <paramref name="frame"/>'s section page at <paramref name="inPage"/>: copied into the heap when the frame is bound.</summary>
    public void Written(ulong frame, ulong inPage, ulong length)
    {
        if (!_any || !_bound.TryGetValue(frame, out var page))
        {
            return;
        }

        Interlocked.Increment(ref _written);
        Copy(page, frame, inPage, length, false);
    }

    /// <summary>A GPU-writable buffer was placed over [<paramref name="offset"/>, + <paramref name="bytes"/>) of <paramref name="chunk"/>, a plain heap: what the GPU writes there a CPU read would miss.</summary>
    public void NoteBuffer(XMemPageChunk chunk, ulong offset, ulong bytes)
    {
        foreach (var range in _ranges.Values)
        {
            if (!ReferenceEquals(range.Chunk, chunk))
            {
                continue;
            }

            ulong last = Math.Min((offset + bytes + PageSize - 1) / PageSize, (ulong)range.Pages.Length);

            for (ulong slot = offset / PageSize; slot < last; slot++)
            {
                range.Pages[slot] |= UnderBuffer;
            }
        }
    }

    /// <summary>
    /// A CPU read of the loader's is about to reach <paramref name="frame"/> at <paramref name="address"/> through a
    /// view of its section: counted when the frame is bound, the first ones logged. False for a frame that is not.
    /// </summary>
    public bool CpuRead(ulong frame, nint address)
    {
        if (!_any || !_bound.TryGetValue(frame, out var page))
        {
            return false;
        }

        long reads = Interlocked.Increment(ref _cpuReads);
        bool written = (page.Range.Pages[page.Offset / PageSize] & UnderBuffer) != 0;

        if (written)
        {
            Interlocked.Increment(ref _cpuReadsUnderBuffers);
        }

        if (reads <= LoggedReads)
        {
            _log.Info($"  [xmem] --plain-video-pages: CPU read {reads} of ours at 0x{address:x} (under a GPU-writable buffer: {written}); it sees the frame's section");
        }

        return true;
    }

    private void Bind(PlainRange range, ulong offset, ulong frame)
    {
        ulong slot = offset / PageSize;
        bool fresh = (range.Pages[slot] & Used) == 0;
        range.Pages[slot] |= Used;
        var page = new PlainPage(range, range.Chunk, offset);

        if (fresh && IsZero(frame))
        {
            Interlocked.Increment(ref _zero);
        }
        else if (Copy(page, frame, 0, PageSize, false))
        {
            Interlocked.Increment(ref _copiedIn);
        }

        _bound[frame] = page;
        _any = true;

        // Mapped at other addresses already: those follow the frame to its heap page.
        if (HomeChanged is not null && MappedTwice(frame))
        {
            Interlocked.Increment(ref _boundLate);
            HomeChanged(frame);
        }
    }

    private void Unbind(ulong frame, PlainPage page)
    {
        if (!_bound.TryRemove(new KeyValuePair<ulong, PlainPage>(frame, page)))
        {
            return;
        }

        CopyBack(page, frame);
        HomeChanged?.Invoke(frame);
    }

    private void CopyBack(PlainPage page, ulong frame)
    {
        if (Copy(page, frame, 0, PageSize, true))
        {
            Interlocked.Increment(ref _copiedBack);
        }
    }

    private bool Copy(PlainPage page, ulong frame, ulong inPage, ulong length, bool back)
    {
        bool copied = _pages.TryLocate(frame, out var section, out ulong sectionOffset)
            && Copies!(new XMemPlainCopy(page.Chunk.Heap, page.Offset, section, sectionOffset, inPage, length, back));

        if (!copied && Interlocked.Increment(ref _failed) == 1)
        {
            _log.Warn($"[xmem] --plain-video-pages: frame 0x{frame:x} could not be copied (back: {back}); its page in plain video memory and its section differ from now on");
        }

        return copied;
    }

    /// <summary>Whether the frame's section page holds only zeros, as a new heap's page does.</summary>
    private bool IsZero(ulong frame)
    {
        if (!_pages.TryLocate(frame, out var section, out ulong offset))
        {
            return false;
        }

        return new ReadOnlySpan<byte>((void*)(section.Window + (nint)offset), (int)PageSize).IndexOfAnyExcept((byte)0) < 0;
    }

    /// <param name="First">The address of the heap's first byte.</param>
    /// <param name="Chunk">The default heap.</param>
    /// <param name="Pages">A state byte per 64 KiB page (<see cref="Used"/>, <see cref="UnderBuffer"/>).</param>
    private sealed record PlainRange(nint First, XMemPageChunk Chunk, byte[] Pages);

    /// <param name="Range">The range whose heap holds the page.</param>
    /// <param name="Chunk">The default heap.</param>
    /// <param name="Offset">The page's offset in the heap.</param>
    private sealed record PlainPage(PlainRange Range, XMemPageChunk Chunk, ulong Offset);
}
