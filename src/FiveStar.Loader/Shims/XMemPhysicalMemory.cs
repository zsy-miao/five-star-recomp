// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims;

/// <summary>
/// The xmem.dll virtual and physical page functions. Physical pages live in pagefile-backed sections
/// (<see cref="XMemPageStore"/>); a MEM_64K_PAGES reservation is a placeholder range (<see cref="XMemReservation"/>) and
/// mapping a page replaces one 64 KiB placeholder with a view of the page's section. A page mapped at two addresses
/// therefore aliases, and a remapped page keeps its contents. Signatures and flags are in docs/loader.md.
/// </summary>
internal sealed unsafe class XMemPhysicalMemory : IDisposable
{
    /// <summary>The mapping unit (see <see cref="XMemPageStore.PageSize"/>).</summary>
    public const ulong PageSize = XMemPageStore.PageSize;

    /// <summary>The standard PAGE_* protection; the bits above are cache and PAGE_GRAPHICS_* (GPU) attributes.</summary>
    private const uint StandardProtectionMask = 0xFF;

    /// <summary>winnt.h PAGE_WRITECOMBINE: the CPU writes the memory combined and is not meant to read it.</summary>
    private const uint PageWriteCombine = 0x400;

    /// <summary>The lowest address a range under <see cref="AddressCeiling"/> starts at: 16 GiB, clear of the game's image at 0x1_4000_0000.</summary>
    private const ulong AddressFloor = 4 * AlignedReservations.Alignment;

    private readonly LoaderLog _log;
    private readonly nint _process;
    private readonly XMemPageStore _pages;
    private readonly XMemReservationTable _reservations = new();
    private readonly List<(nint Address, nuint Size)> _placeholders = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, nint> _frameAddresses = new();
    private readonly Dictionary<ulong, List<nint>> _mappings = [];
    private XMemReservation? _lastCpuReservation;
    private Action<nint, ulong, ulong>? _pageChanged;
    private Action<nint, ulong>? _written;

    public XMemPhysicalMemory(LoaderLog log)
    {
        _log = log;
        _process = Kernel32.GetCurrentProcess();
        _pages = new XMemPageStore(_process);
        BarPages = new XMemBarPages(_pages, _reservations, _process, log);
        PlainPages = new XMemPlainPages(_pages, log) { HomeChanged = Refollow, MappedTwice = MappedTwice, FrameAt = FrameAt };
    }

    public long LivePages => _pages.LivePages;

    /// <summary>Placeholder pieces in video memory (<c>--bar-pool-pieces</c>).</summary>
    public XMemBarPages BarPages { get; }

    /// <summary>Ranges with a home in plain video memory (<c>--plain-video-pages</c>).</summary>
    public XMemPlainPages PlainPages { get; }

    /// <summary>
    /// The bases XMemVirtualAlloc gave out as plain VirtualAlloc memory, for the memory map (--memory-map); the game
    /// frees them with its own VirtualFree, so a base may be stale.
    /// </summary>
    public AllocationBases PlainAllocations { get; } = new();

    /// <summary>The GPU access of those allocations, from their flags.</summary>
    public GraphicsAllocations Graphics { get; } = new();

    /// <summary>
    /// Allocates graphics memory the game commits as CPU write-combined with GPU access, at an address of the system's
    /// choice, by size; 0 leaves it to VirtualAlloc. Set with <c>--bar-graphics-memory</c> (<see cref="D3D12X.BarHeapMemory"/>).
    /// </summary>
    public Func<nuint, nint>? WriteCombinedGraphicsMemory { get; set; }

    /// <summary>
    /// With <c>--raytracing</c>, 1 TiB: ranges whose address the game leaves to the system lie below it, as on the
    /// console, whose GPU addresses have 40 bits. The traversal programs keep bits 39..8 of an acceleration structure's
    /// address, so a structure above it is never reached (docs/raytracing.md). 0, the default, leaves the address to
    /// the system. That the console keeps title memory below 2^40 is VKtory's finding (GPL-3.0,
    /// github.com/vktory6/VKtory, crates/victory-hle/src/modules/xmem.rs at 74587c3); the code is ours.
    /// </summary>
    public ulong AddressCeiling { get; set; }

    /// <summary>
    /// <c>void* XMemVirtualAlloc(void* address, SIZE_T size, DWORD allocationType, uint64 xmemFlags, DWORD protect)</c>.
    /// MEM_RESERVE_PLACEHOLDER makes a placeholder the game splits itself; MEM_64K_PAGES without MEM_COMMIT makes a
    /// mappable reservation (in an existing placeholder with MEM_REPLACE_PLACEHOLDER); anything else is VirtualAlloc
    /// with MEM_RESERVE/MEM_COMMIT and the low protection byte.
    /// </summary>
    public nint VirtualAlloc(nint address, nuint size, uint allocationType, ulong xmemFlags, uint protect)
    {
        nint result;

        var census = Memory.MemoryCensus.Active;

        if ((allocationType & MemoryConstants.MemReservePlaceholder) != 0)
        {
            result = ReserveGamePlaceholder(address, size);
        }
        else if ((allocationType & MemoryConstants.MemPhysical) != 0 && (allocationType & Win32Constants.MemCommit) == 0)
        {
            result = ReserveMappable(address, size, allocationType, protect);
            census?.Allocations.Add((ulong)result, size, CensusKind(protect), allocationType, xmemFlags, protect);
        }
        else
        {
            // Write-watched for the census, and for the CPU-mapped textures convert-once checks only when written.
            result = Allocate(address, size, allocationType, protect, census is not null || D3D12X.Resources.TextureConversion.Enabled);
            PlainAllocations.Add(result);
            Graphics.Add(result, size, allocationType, protect);

            // --bar-graphics-memory-mib: the system memory after the heap is an allocation of its own, the same kind.
            if (D3D12X.BarHeapMemory.Active?.TryGet(result, out _, out ulong heapBytes) == true && heapBytes < size)
            {
                Graphics.Add(result + (nint)heapBytes, size - heapBytes, allocationType, protect);
            }

            census?.Allocations.Add((ulong)result, size, "commit", allocationType, xmemFlags, protect);
        }

        if (_log.DetailEnabled)
        {
            _log.Detail($"  [xmem] XMemVirtualAlloc(0x{address:x}, 0x{size:x}, type=0x{allocationType:x}, flags=0x{xmemFlags:x}, protect=0x{protect:x}) -> 0x{result:x}");
        }

        return result;
    }

    /// <summary><c>BOOL XMemAllocatePhysicalPages(DWORD flags, ULONG_PTR* count, ULONG_PTR* frames)</c>: *count becomes the number allocated.</summary>
    public int AllocatePages(ulong flags, ulong* count, ulong* frames)
    {
        if (count == null || frames == null)
        {
            return 0;
        }

        ulong requested = *count;
        *count = _pages.Allocate(requested, frames);
        _log.Detail($"  [xmem] XMemAllocatePhysicalPages(flags=0x{flags:x}, count={requested}) -> {*count}");

        if (*count != requested)
        {
            _log.Warn($"[xmem] XMemAllocatePhysicalPages: only {*count} of {requested} pages");
        }

        return 1;
    }

    /// <summary><c>BOOL XMemFreePhysicalPages(ULONG_PTR count, ULONG_PTR* frames)</c>.</summary>
    public int FreePages(ulong count, ulong* frames)
    {
        if (frames == null)
        {
            return 0;
        }

        BarPages.Freed(count, frames);
        PlainPages.Freed(count, frames);
        _pages.Free(count, frames);

        return 1;
    }

    /// <summary>
    /// <c>void* XMemMapPhysicalPages(void* address, ULONG_PTR count, ULONG_PTR* frames)</c>: returns the address, or 0
    /// on failure. Pages already mapped are replaced; a null array unmaps and keeps the reservation.
    /// </summary>
    public nint MapPages(nint address, ulong count, ulong* frames)
    {
        bool mapped = true;

        for (ulong i = 0; i < count; i++)
        {
            ulong frame = frames == null ? 0 : frames[i];
            mapped &= MapOne(address + (nint)(i * PageSize), frame);
        }

        if (frames == null)
        {
            CoalesceIfWhole(address, count * PageSize);
        }

        if (!mapped)
        {
            _log.Warn($"[xmem] XMemMapPhysicalPages(0x{address:x}, {count} pages) failed");

            return 0;
        }

        return address;
    }

    /// <summary>
    /// <c>BOOL XMemMapPhysicalPagesScatter(void** addresses, ULONG_PTR count, ULONG_PTR* frames)</c>: one page per
    /// address; a 0 entry or a null array unmaps. The game breaks into the debugger when this returns FALSE.
    /// </summary>
    public int MapPagesScatter(nint* addresses, ulong count, ulong* frames)
    {
        if (addresses == null)
        {
            return 0;
        }

        bool mapped = true;

        for (ulong i = 0; i < count; i++)
        {
            ulong frame = frames == null ? 0 : frames[i];
            mapped &= MapOne(addresses[i], frame);
        }

        if (!mapped)
        {
            _log.Warn($"[xmem] XMemMapPhysicalPagesScatter({count} pages): a mapping failed");

            return 0;
        }

        return 1;
    }

    /// <summary>
    /// D3D12.X queue CopyPageMappingsBatchX (<see cref="D3D12X.QueuePageMappings"/>): maps pages of a pool (a range the
    /// game mapped physical pages into) at each batch's destination, range by range: kind 0 the pool pages from
    /// <c>Start</c> in order, 1 pool page <c>Start</c> at every page, 2 unmapped, 3 left as they are. False when a range
    /// names pages past the pool or a mapping fails; the other ranges are still mapped.
    /// </summary>
    public bool CopyPageMappings(uint count, PageBatch* batches, nint pool, uint poolPages)
    {
        bool mapped = true;
        nint poolCpu = CpuAddress(pool);

        for (uint b = 0; b < count && batches != null; b++)
        {
            var batch = batches[b];
            nint at = (nint)batch.Destination;

            for (uint r = 0; r < batch.Count && batch.Ranges != null; r++)
            {
                var range = batch.Ranges[r];
                mapped &= MapRange(at, range, poolCpu, poolPages);
                at += (nint)(range.Count * PageSize);
            }
        }

        if (!mapped)
        {
            _log.Warn("[xmem] CopyPageMappingsBatchX: a page mapping failed");
        }

        return mapped;
    }

    private bool MapRange(nint destination, PageRange range, nint pool, uint poolPages)
    {
        bool mapped = true;

        for (uint k = 0; k < range.Count; k++)
        {
            nint at = destination + (nint)(k * PageSize);

            switch (range.Kind)
            {
                case PageRange.PoolPages when (ulong)range.Start + range.Count <= poolPages:
                    mapped &= MapOne(at, FrameAt(pool + (nint)((range.Start + k) * PageSize)));
                    break;
                case PageRange.OnePoolPage when range.Start < poolPages:
                    mapped &= MapOne(at, FrameAt(pool + (nint)(range.Start * PageSize)));
                    break;
                case PageRange.Unmapped:
                    mapped &= MapOne(at, 0);
                    break;
                case PageRange.Unchanged:
                    break;
                default:
                    return false;
            }
        }

        return mapped;
    }

    /// <summary>The frame mapped at <paramref name="address"/> (not translated by <see cref="CpuAddress"/>); 0 when none is.</summary>
    [HotPath]
    public ulong FrameAt(nint address)
    {
        return _reservations.Find(address)?.FrameAt(address) ?? 0;
    }

    /// <summary>
    /// The section and byte offset of the page mapped at <paramref name="address"/>: what a GPU heap over the same
    /// memory needs. In a range behind the BAR (<see cref="XMemBarPages"/>) the range's heap and the offset in the range;
    /// for a frame with a home in plain video memory (<see cref="XMemPlainPages"/>) that heap and the frame's page in it.
    /// False when nothing is mapped there.
    /// </summary>
    public bool TryLocate(nint address, [NotNullWhen(true)] out XMemPageChunk? chunk, out ulong offset)
    {
        chunk = null;
        offset = 0;
        address = CpuAddress(address);
        var reservation = _reservations.Find(address);

        var bar = reservation?.Bar;

        if (reservation is not null && bar is not null)
        {
            chunk = bar;
            offset = (ulong)(address - bar.Window);

            return reservation.FrameAt(address) != 0;
        }

        // A frame with a home in plain video memory is reached there at every address it is mapped at.
        if (reservation is not null && PlainPages.TryFind(reservation.FrameAt(address), out var plain, out ulong plainOffset))
        {
            chunk = plain;
            offset = plainOffset + ((ulong)(address - reservation.Address) % PageSize);

            return true;
        }

        return TryLocateSection(reservation, address, out chunk, out offset);
    }

    /// <summary>
    /// As <see cref="TryLocate"/>, for a CPU read through the chunk's <see cref="XMemPageChunk.Window"/>: for a frame with
    /// a plain home (<see cref="XMemPlainPages"/>, no CPU mapping) the frame's section, and the read is counted.
    /// </summary>
    public bool TryLocateCpu(nint address, [NotNullWhen(true)] out XMemPageChunk? chunk, out ulong offset)
    {
        nint cpu = CpuAddress(address);
        var reservation = _reservations.Find(cpu);

        if (reservation is null || !PlainPages.CpuRead(reservation.FrameAt(cpu), cpu))
        {
            return TryLocate(address, out chunk, out offset);
        }

        return TryLocateSection(reservation, cpu, out chunk, out offset);
    }

    /// <summary>
    /// A CPU pointer of the loader's into game memory at <paramref name="address"/> is handed out: counted when the page
    /// has a plain home (<see cref="XMemPlainPages"/>), where the CPU's view lacks what the GPU wrote.
    /// </summary>
    [HotPath]
    public void NotePlainRead(nint address)
    {
        if (XMemPlainPages.Enabled)
        {
            _ = PlainPages.CpuRead(FrameAt(address), address);
        }
    }

    private bool TryLocateSection(XMemReservation? reservation, nint address, [NotNullWhen(true)] out XMemPageChunk? chunk, out ulong offset)
    {
        chunk = null;
        offset = 0;

        if (reservation is null || !_pages.TryLocate(reservation.FrameAt(address), out chunk, out ulong pageOffset))
        {
            return false;
        }

        offset = pageOffset + ((ulong)(address - reservation.Address) % PageSize);

        return true;
    }

    /// <summary>
    /// Copies <paramref name="data"/> into physical pages by frame number, as the console's DirectStorage does for a
    /// page-list destination: from byte <paramref name="offset"/> of the page <paramref name="frames"/>[0] names, on
    /// through the next frames one 64 KiB page each. False when a frame is not one the store handed out.
    /// </summary>
    public bool WriteFrames(ulong* frames, ulong offset, ReadOnlySpan<byte> data)
    {
        ulong index = offset / PageSize;
        ulong inPage = offset % PageSize;

        while (!data.IsEmpty)
        {
            if (!TryFramePage(frames[index], out nint page))
            {
                return false;
            }

            int length = (int)Math.Min((ulong)data.Length, PageSize - inPage);
            data[..length].CopyTo(new Span<byte>((void*)(page + (nint)inPage), length));
            PlainPages.Written(frames[index], inPage, (ulong)length);

            if (ReportEveryMapping)
            {
                NoteFrameWritten(frames[index], inPage, (ulong)length);
            }
            else if (_frameAddresses.TryGetValue(frames[index], out nint mapped))
            {
                Volatile.Read(ref _written)?.Invoke(mapped + (nint)inPage, (ulong)length);
            }

            data = data[length..];
            inPage = 0;
            index++;
        }

        return true;
    }

    /// <summary>Where <paramref name="frame"/>'s bytes are: its page in video memory when bound there, else the store's view of its section page.</summary>
    private bool TryFramePage(ulong frame, out nint page)
    {
        if (BarPages.TryFind(frame, out page))
        {
            return true;
        }

        if (!_pages.TryLocate(frame, out var chunk, out ulong offset))
        {
            return false;
        }

        page = chunk.Window + (nint)offset;

        return true;
    }

    /// <summary>
    /// Where the CPU reads <paramref name="address"/>: the same offset in the paired CPU reservation for an address in
    /// a GPU-only alias (<see cref="XMemReservation.CpuView"/>), else the address itself.
    /// </summary>
    [HotPath]
    public nint CpuAddress(nint address)
    {
        var reservation = _reservations.Find(address);

        if (reservation is null)
        {
            return address;
        }

        var cpu = reservation.CpuView;

        if (cpu is null)
        {
            return address;
        }

        return cpu.Address + (address - reservation.Address);
    }

    /// <summary>
    /// Where the GPU addresses the page the CPU maps at <paramref name="address"/>: the same offset in the GPU-only
    /// alias of its reservation; 0 when it has none.
    /// </summary>
    public nint GpuAlias(nint address)
    {
        var reservation = _reservations.Find(address);
        var alias = reservation?.GpuAlias;

        if (reservation is null || alias is null)
        {
            return 0;
        }

        return alias.Address + (address - reservation.Address);
    }

    /// <summary>
    /// Adds <paramref name="changed"/> to the calls made (address, previous frame, new frame; 0 is none) every time the
    /// frame at a mapped address changes: a remap, an unmap or a first mapping, from the thread that made it.
    /// </summary>
    public void ObservePages(Action<nint, ulong, ulong> changed)
    {
        lock (_placeholders)
        {
            Volatile.Write(ref _pageChanged, (Action<nint, ulong, ulong>)Delegate.Combine(_pageChanged, changed));
        }
    }

    /// <summary>
    /// Adds <paramref name="written"/> to the calls made (address, bytes) when memory changes behind the CPU's back: a
    /// DirectStorage request writes physical pages (<see cref="WriteFrames"/>, at the address the page is mapped at last)
    /// or game memory (<see cref="NoteWritten"/>). Textures filled from that memory are stale until refreshed.
    /// </summary>
    public void ObserveWrites(Action<nint, ulong> written)
    {
        lock (_placeholders)
        {
            Volatile.Write(ref _written, (Action<nint, ulong>)Delegate.Combine(_written, written));
        }
    }

    /// <summary>A DirectStorage request wrote <paramref name="bytes"/> bytes of game memory at <paramref name="address"/>.</summary>
    public void NoteWritten(nint address, ulong bytes)
    {
        Volatile.Read(ref _written)?.Invoke(address, bytes);
    }

    /// <summary>Calls <paramref name="visit"/> (address, frame) for every page mapped now, in address order per reservation.</summary>
    public void VisitMapped(Action<nint, ulong> visit)
    {
        foreach (var reservation in _reservations.Snapshot())
        {
            for (ulong offset = 0; offset < reservation.Size; offset += PageSize)
            {
                nint address = reservation.Address + (nint)offset;
                ulong frame = reservation.FrameAt(address);

                if (frame != 0)
                {
                    visit(address, frame);
                }
            }
        }
    }

    /// <summary>
    /// Calls <paramref name="visit"/> (address, read-only) for every page the CPU has mapped now, with whether its view is
    /// read-only; the memory census guards them (<see cref="Memory.CensusGuards"/>).
    /// </summary>
    public void VisitMappedPages(Action<nint, bool> visit)
    {
        foreach (var reservation in _reservations.Snapshot())
        {
            bool readOnly = reservation.ViewProtection == Win32Constants.PageReadOnly;

            for (ulong offset = 0; offset < reservation.Size; offset += PageSize)
            {
                nint address = reservation.Address + (nint)offset;

                if (reservation.FrameAt(address) != 0)
                {
                    visit(address, readOnly);
                }
            }
        }
    }

    /// <summary>The lowest and highest address of every reservation; (0, 0) for none.</summary>
    public (ulong Low, ulong High) ReservedBounds()
    {
        ulong low = ulong.MaxValue;
        ulong high = 0;

        foreach (var reservation in _reservations.Snapshot())
        {
            low = Math.Min(low, (ulong)reservation.Address);
            high = Math.Max(high, (ulong)reservation.Address + reservation.Size);
        }

        if (high == 0)
        {
            return (0, 0);
        }

        return (low, high);
    }

    /// <summary>Whether a page is mapped at <paramref name="address"/> (after <see cref="CpuAddress"/>); false outside every reservation.</summary>
    [HotPath]
    public bool IsMapped(nint address)
    {
        var reservation = _reservations.Find(address);

        return reservation is not null && reservation.FrameAt(address) != 0;
    }

    /// <summary>Whether <paramref name="address"/> lies in a mappable reservation.</summary>
    [HotPath]
    public bool IsReserved(nint address)
    {
        return _reservations.Find(address) is not null;
    }

    public void Dispose()
    {
        foreach (var reservation in _reservations.TakeAll())
        {
            reservation.Release();
        }

        _pages.Dispose();
    }

    private bool MapOne(nint address, ulong frame)
    {
        var reservation = _reservations.Find(address);

        if (reservation is null)
        {
            return false;
        }

        ulong previous = reservation.FrameAt(address);
        bool mapped;

        if (reservation.Bar is not null)
        {
            mapped = BarPages.Map(reservation, address, frame);
        }
        else if (frame == 0)
        {
            mapped = reservation.Unmap(address);
        }
        else
        {
            BarPages.BeforeView(frame);
            mapped = _pages.TryLocate(frame, address, reservation.Origin, out var chunk, out ulong offset) && reservation.Map(address, frame, chunk, offset);
        }

        if (mapped && previous != frame)
        {
            NoteFrame(address, previous, frame);
            PlainHome(reservation, address, previous, frame);
            Volatile.Read(ref _pageChanged)?.Invoke(address, previous, frame);
        }

        return mapped;
    }

    /// <summary>
    /// <c>--plain-video-pages</c>, before the address map hears of the mapping, so a view it makes reads the heap as it is
    /// from now on: a frame mapped into a range with a plain home is bound to its heap page there; one mapped elsewhere is
    /// counted when it is bound already.
    /// </summary>
    private void PlainHome(XMemReservation reservation, nint address, ulong previous, ulong frame)
    {
        if (reservation.Plain is not null)
        {
            PlainPages.Changed(reservation, address, previous, frame);
        }
        else
        {
            PlainPages.MappedAgain(frame);
        }

        GuardPlain(reservation, address, frame);
    }

    /// <summary>The CPU's view at <paramref name="address"/> of a frame with a plain home is guarded, so a touch is counted (<see cref="XMemPlainPages.Guarded"/>).</summary>
    private void GuardPlain(XMemReservation reservation, nint address, ulong frame)
    {
        if (XMemPlainPages.Guarded && frame != 0 && reservation.Bar is null && PlainPages.TryFind(frame, out _, out _))
        {
            PlainPages.Guard((nint)((ulong)address & ~(PageSize - 1)), reservation.ViewProtection);
        }
    }

    /// <summary>Whether <paramref name="frame"/> is mapped at more than one address now (known with <see cref="ReportEveryMapping"/>).</summary>
    private bool MappedTwice(ulong frame)
    {
        lock (_mappings)
        {
            return _mappings.TryGetValue(frame, out var pages) && pages.Count > 1;
        }
    }

    /// <summary>The home of <paramref name="frame"/> changed: every address it is mapped at is announced again, so the address map follows it.</summary>
    private void Refollow(ulong frame)
    {
        nint[] pages = [];

        lock (_mappings)
        {
            if (_mappings.TryGetValue(frame, out var mapped))
            {
                pages = [.. mapped];
            }
        }

        var changed = Volatile.Read(ref _pageChanged);

        foreach (nint page in pages)
        {
            changed?.Invoke(page, frame, frame);
            var reservation = _reservations.Find(page);

            if (reservation is not null)
            {
                GuardPlain(reservation, page, frame);
            }
        }
    }

    /// <summary>
    /// Keeps where each frame is mapped last (a page of <paramref name="address"/>), so a write into the frame names the
    /// memory it changed; an unmapped frame's entry goes once nothing else took it.
    /// </summary>
    private void NoteFrame(nint address, ulong previous, ulong frame)
    {
        nint page = (nint)((ulong)address & ~(PageSize - 1));

        if (ReportEveryMapping)
        {
            NoteMapping(page, previous, frame);
        }

        if (previous != 0)
        {
            _frameAddresses.TryRemove(new KeyValuePair<ulong, nint>(previous, page));
        }

        if (frame != 0)
        {
            _frameAddresses[frame] = page;
        }
    }

    /// <summary>
    /// <c>--texture-convert-once</c>: a DirectStorage write into a frame is reported at every address the frame is mapped
    /// at, not only the last one (a pool page may be mapped at several; textures over the others kept their old bytes:
    /// most of w481's unreported texture changes were in pages DirectStorage wrote).
    /// </summary>
    public static bool ReportEveryMapping { get; set; }

    private void NoteMapping(nint page, ulong previous, ulong frame)
    {
        lock (_mappings)
        {
            if (previous != 0 && _mappings.TryGetValue(previous, out var old))
            {
                old.Remove(page);

                if (old.Count == 0)
                {
                    _mappings.Remove(previous);
                }
            }

            if (frame == 0)
            {
                return;
            }

            if (!_mappings.TryGetValue(frame, out var pages))
            {
                pages = [];
                _mappings[frame] = pages;
            }

            if (!pages.Contains(page))
            {
                pages.Add(page);
            }
        }
    }

    private void NoteFrameWritten(ulong frame, ulong inPage, ulong length)
    {
        nint[] pages;

        lock (_mappings)
        {
            if (!_mappings.TryGetValue(frame, out var mapped))
            {
                return;
            }

            pages = [.. mapped];
        }

        var written = Volatile.Read(ref _written);

        foreach (nint page in pages)
        {
            written?.Invoke(page + (nint)inPage, length);
        }
    }

    /// <summary>Whether the page at <paramref name="address"/> is mapped read-write at that address (an XMem view the CPU may write).</summary>
    public bool IsReadWriteView(nint address)
    {
        var reservation = _reservations.Find(address);

        return reservation is not null && reservation.FrameAt(address) != 0 && reservation.ViewProtection == Win32Constants.PageReadWrite;
    }

    private void CoalesceIfWhole(nint address, ulong size)
    {
        var reservation = _reservations.Find(address);

        if (reservation is not null && reservation.Address == address && reservation.Size == size)
        {
            reservation.Coalesce();
        }
    }

    /// <summary>A placeholder the game splits into reservations itself; remembered as their common origin.</summary>
    private nint ReserveGamePlaceholder(nint address, nuint size)
    {
        nint result = ReservePlaceholder(address, size);

        if (result != 0)
        {
            lock (_placeholders)
            {
                _placeholders.Add((result, size));
            }
        }

        return result;
    }

    /// <summary>The game placeholder holding <paramref name="address"/> (the last one made there), else the address.</summary>
    private nint OriginOf(nint address)
    {
        lock (_placeholders)
        {
            for (int i = _placeholders.Count - 1; i >= 0; i--)
            {
                var (start, size) = _placeholders[i];

                if ((nuint)(address - start) < size)
                {
                    return start;
                }
            }
        }

        return address;
    }

    private nint ReservePlaceholder(nint address, nuint size)
    {
        const uint type = Win32Constants.MemReserve | MemoryConstants.MemReservePlaceholder;

        if (address == 0)
        {
            return OnLine(size, type, Win32Constants.PageNoAccess);
        }

        return KernelBase.VirtualAlloc2(_process, address, size, type, Win32Constants.PageNoAccess, null, 0);
    }

    /// <summary>
    /// A range the game left the address of to the system, on a 4 GiB line as on the console
    /// (<see cref="AlignedReservations"/>), else anywhere.
    /// </summary>
    private nint OnLine(nuint size, uint type, uint protection)
    {
        nint result = Aligned(size, type, protection);

        if (result != 0)
        {
            return result;
        }

        _log.Warn($"[xmem] no 4 GiB-aligned range of 0x{size:x} bytes (error {Marshal.GetLastPInvokeError()}): allocated anywhere");

        return KernelBase.VirtualAlloc2(_process, 0, size, type, protection, null, 0);
    }

    /// <summary>
    /// A range on a 4 GiB line: below <see cref="AddressCeiling"/> when one is set and the system has room there, else
    /// anywhere (0 when it has no such line at all).
    /// </summary>
    private nint Aligned(nuint size, uint type, uint protection)
    {
        ulong ceiling = AddressCeiling;

        if (ceiling != 0)
        {
            nint low = AlignedReservations.Allocate(_process, size, type, protection, AlignedReservations.Alignment, AddressFloor, ceiling - 1);

            if (low != 0)
            {
                return low;
            }

            _log.Warn($"[xmem] no range of 0x{size:x} bytes below 0x{ceiling:x} (error {Marshal.GetLastPInvokeError()}): allocated above it, where the ray-tracing programs cannot reach");
        }

        return AlignedReservations.Allocate(_process, size, type, protection);
    }

    private nint ReserveMappable(nint address, nuint size, uint allocationType, uint protect)
    {
        nint result = address;

        // With MEM_REPLACE_PLACEHOLDER the range is already a placeholder the game split off; it stays one until mapped.
        if ((allocationType & MemoryConstants.MemReplacePlaceholder) == 0)
        {
            result = ReservePlaceholder(address, size);
        }

        // --bar-pool-pieces: a write-combined piece of a game placeholder becomes video memory at its address (not the
        // ranges the game reserves anew, such as its 1.6 GiB one).
        XMemPageChunk? bar = null;
        bool piece = (allocationType & MemoryConstants.MemReplacePlaceholder) != 0;

        if (piece && result != 0 && BarPages.Wants(size, allocationType, protect))
        {
            bar = BarPages.Reserve(result, size);
        }

        // --plain-video-pages: a write-combined, GPU-writable range the game reserves anew (its 1.6 GiB one) gets a
        // default heap the GPU reaches its pages in.
        XMemPageChunk? plain = null;

        if (!piece && result != 0 && PlainPages.Wants(size, allocationType, protect))
        {
            plain = PlainPages.Reserve(result, size, out _);
        }

        if (result != 0)
        {
            var reservation = new XMemReservation(_process, result, size, ViewProtection(protect), OriginOf(result)) { Bar = bar, Plain = plain };
            PairGpuAlias(reservation, protect);
            _reservations.Add(reservation);
        }

        return result;
    }

    /// <summary>
    /// The game reserves its streaming range twice, a CPU range (protect PAGE_READWRITE) and then a GPU-only range of
    /// the same size (PAGE_NOACCESS | PAGE_GRAPHICS_NOACCESS, 0x141E6C1A6 and 0x141E6C1CB), and maps pages only into
    /// the first; its GPU addresses are CPU address - CPU base + GPU base (0x144ECC8F0). Such a second range becomes
    /// an alias of the first.
    /// </summary>
    private void PairGpuAlias(XMemReservation reservation, uint protect)
    {
        bool gpuOnly = (protect & StandardProtectionMask) == Win32Constants.PageNoAccess && (protect & ~StandardProtectionMask) != 0;
        var previous = _lastCpuReservation;

        if (!gpuOnly)
        {
            _lastCpuReservation = reservation;

            return;
        }

        if (previous is not null && previous.Size == reservation.Size)
        {
            reservation.CpuView = previous;
            previous.GpuAlias = reservation;
            _log.Detail($"  [xmem] 0x{reservation.Address:x} (GPU only) aliases the pages of 0x{previous.Address:x}");
        }

        _lastCpuReservation = null;
    }

    /// <summary>
    /// Memory the game commits itself. With <paramref name="watched"/> (the memory census) a new range is made with
    /// MEM_WRITE_WATCH, so the census can ask which pages the CPU wrote; a commit inside an existing range or a
    /// placeholder replaced is made as before (write watch is set when a range is reserved).
    /// </summary>
    private nint Allocate(nint address, nuint size, uint allocationType, uint protect, bool watched)
    {
        uint type = allocationType & Win32Constants.MemReserveCommit;

        if (address == 0 || type == 0)
        {
            type |= Win32Constants.MemReserve;
        }

        uint protection = protect & StandardProtectionMask;

        if (protection == 0)
        {
            protection = Win32Constants.PageReadWrite;
        }

        if ((allocationType & MemoryConstants.MemReplacePlaceholder) != 0)
        {
            return KernelBase.VirtualAlloc2(_process, address, size, type | MemoryConstants.MemReplacePlaceholder, protection, null, 0);
        }

        nint bar = BarMemory(address, size, allocationType, protect);

        if (bar != 0)
        {
            return bar;
        }

        if (watched && (type & Win32Constants.MemReserve) != 0)
        {
            return AllocateWatched(address, size, type, protection);
        }

        if (address == 0)
        {
            return OnLine(size, type, protection);
        }

        return Kernel32.VirtualAlloc(address, size, type, protection);
    }

    /// <summary>
    /// Committed memory the CPU writes combined and the GPU may use, at an address of the system's choice, from
    /// <see cref="WriteCombinedGraphicsMemory"/>: the console's GPU-side memory, which the game does not read back with the
    /// CPU. 0 for anything else, or when it declines.
    /// </summary>
    private nint BarMemory(nint address, nuint size, uint allocationType, uint protect)
    {
        var allocate = WriteCombinedGraphicsMemory;

        if (allocate is null || address != 0 || (allocationType & Win32Constants.MemCommit) == 0 || (protect & PageWriteCombine) == 0
            || (protect & StandardProtectionMask) != Win32Constants.PageReadWrite || GraphicsAllocations.Classify(allocationType, protect) == GraphicsAccess.None)
        {
            return 0;
        }

        return allocate(size);
    }

    /// <summary>A range reserved with MEM_WRITE_WATCH and noted for the census's scans; as before when the kernel refuses the flag.</summary>
    private nint AllocateWatched(nint address, nuint size, uint type, uint protection)
    {
        uint watchedType = type | MemoryConstants.MemWriteWatch;
        nint result;

        if (address == 0)
        {
            result = Aligned(size, watchedType, protection);
        }
        else
        {
            result = Kernel32.VirtualAlloc(address, size, watchedType, protection);
        }

        if (result == 0)
        {
            _log.Warn($"[memory census] no write-watched range of 0x{size:x} bytes (error {Marshal.GetLastPInvokeError()}): not watched");

            if (address == 0)
            {
                return OnLine(size, type, protection);
            }

            return Kernel32.VirtualAlloc(address, size, type, protection);
        }

        Memory.MemoryCensus.Active?.WriteWatch.Add(result, size);

        return result;
    }

    /// <summary>The census kind of a mappable reservation: a GPU-only alias range, or one whose pages the CPU maps.</summary>
    private static string CensusKind(uint protect)
    {
        if ((protect & StandardProtectionMask) == Win32Constants.PageNoAccess && (protect & ~StandardProtectionMask) != 0)
        {
            return "alias";
        }

        return "pages";
    }

    /// <summary>
    /// Views are read-only when the CPU protection is PAGE_READONLY and read-write otherwise, PAGE_NOACCESS included:
    /// the game reserves GPU-only ranges (PAGE_NOACCESS | PAGE_GRAPHICS_NOACCESS) that the D3D12 shim reaches through
    /// the CPU. Cache attributes (PAGE_WRITECOMBINE, PAGE_NOCACHE) cannot differ between views of one section and are dropped.
    /// </summary>
    private static uint ViewProtection(uint protect)
    {
        uint protection = (protect & StandardProtectionMask) == Win32Constants.PageReadOnly ? Win32Constants.PageReadOnly : Win32Constants.PageReadWrite;

        return protection;
    }
}
