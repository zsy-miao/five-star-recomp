// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Where the CPU reads console GPU memory: an address in a GPU-only alias goes to its CPU range
/// (<see cref="XMemPhysicalMemory.CpuAddress"/>); in an XMem reservation every 64 KiB page of the range must be mapped,
/// elsewhere every byte must be committed and readable (memory the game committed itself). Reading anything else
/// would fault, so such a range has no source.
/// </summary>
internal sealed unsafe class GameMemorySource : IConstantSource
{
    /// <summary>PAGE_NOACCESS and PAGE_GUARD: committed pages the CPU cannot read (winnt.h).</summary>
    private const uint UnreadableProtection = Win32Constants.PageNoAccess | Win32Constants.PageGuard;

    private readonly XMemPhysicalMemory _memory;

    public GameMemorySource(XMemPhysicalMemory memory)
    {
        _memory = memory;
    }

    /// <summary>The XMem pages this source reads.</summary>
    public XMemPhysicalMemory Memory => _memory;

    /// <summary>A CPU pointer to <paramref name="size"/> readable bytes at console GPU address <paramref name="address"/>, or null.</summary>
    [HotPath]
    public byte* Find(ulong address, ulong size)
    {
        if (address == 0 || size == 0)
        {
            return null;
        }

        nint cpu = _memory.CpuAddress((nint)address);
        bool readable = _memory.IsReserved(cpu) ? AllMapped(cpu, size) : AllCommitted(cpu, size);

        if (!readable)
        {
            return null;
        }

        _memory.NotePlainRead(cpu);

        return (byte*)cpu;
    }

    /// <summary>Whether console GPU address <paramref name="address"/> lies in an XMem reservation (memory the game maps pages into, now or later).</summary>
    public bool InReservation(ulong address)
    {
        return address != 0 && _memory.IsReserved(_memory.CpuAddress((nint)address));
    }

    /// <summary>
    /// Copies <paramref name="size"/> bytes at console GPU address <paramref name="address"/> of an XMem reservation into
    /// <paramref name="destination"/> page by page, through the kernel (a page may be unmapped meanwhile): each 64 KiB
    /// page from where a frame is mapped for it, the CPU range or the GPU-only alias itself, and zeros for a page mapped
    /// nowhere (a mip the game has not streamed in; the console reads such pages as zeros). Returns the pages copied.
    /// </summary>
    public long Gather(ulong address, ulong size, byte* destination)
    {
        ulong pageSize = XMemPhysicalMemory.PageSize;
        nint process = Kernel32.GetCurrentProcess();
        long copied = 0;

        for (ulong done = 0; done < size;)
        {
            ulong at = address + done;
            ulong length = Math.Min(size - done, pageSize - (at % pageSize));
            nint source = MappedAt((nint)at);
            nuint read = 0;

            // The frame through the store's view of its section, which is never unmapped or guarded (the memory census
            // guards the game's views); else through the kernel, as a page may be unmapped meanwhile.
            if (source != 0 && _memory.TryLocateCpu(source, out var chunk, out ulong offset))
            {
                Copy(chunk, offset, destination + done, length);
                copied++;
            }
            else if (source == 0 || Kernel32.ReadProcessMemory(process, source, destination + done, (nuint)length, &read) == 0 || read != (nuint)length)
            {
                new Span<byte>(destination + done, (int)length).Clear();
            }
            else
            {
                copied++;
            }

            done += length;
        }

        return copied;
    }

    /// <inheritdoc/>
    public bool TryResolve(ulong address, ulong size, out nint window, out nint cpu, out ulong frame)
    {
        ulong pageSize = XMemPhysicalMemory.PageSize;
        window = 0;
        frame = 0;
        cpu = 0;

        if (address == 0 || size == 0 || (address % pageSize) + size > pageSize)
        {
            return false;
        }

        nint mapped = MappedAt((nint)address);

        if (mapped == 0 || !_memory.TryLocateCpu(mapped, out var chunk, out ulong offset))
        {
            return false;
        }

        frame = _memory.FrameAt(mapped);
        cpu = mapped;
        window = chunk.Window + (nint)offset;

        return frame != 0;
    }

    /// <inheritdoc/>
    [HotPath]
    public ulong FrameAt(nint cpu)
    {
        return _memory.FrameAt(cpu);
    }

    /// <summary>
    /// Copies <paramref name="size"/> bytes at console GPU address <paramref name="address"/> into
    /// <paramref name="destination"/> without reading the game's own views, which another thread may unmap between a check
    /// and the read: in an XMem reservation each page through the store's view of its frame (never unmapped), elsewhere
    /// through the kernel. False, with <paramref name="destination"/> partly written, when a page is mapped nowhere or a
    /// byte cannot be read.
    /// </summary>
    [HotPath]
    public bool TryRead(ulong address, ulong size, byte* destination)
    {
        if (address == 0 || size == 0)
        {
            return false;
        }

        nint process = Kernel32.GetCurrentProcess();
        nuint read = 0;

        if (!InReservation(address))
        {
            nint cpu = _memory.CpuAddress((nint)address);

            return Kernel32.ReadProcessMemory(process, cpu, destination, (nuint)size, &read) != 0 && read == (nuint)size;
        }

        ulong pageSize = XMemPhysicalMemory.PageSize;

        for (ulong done = 0; done < size;)
        {
            ulong at = address + done;
            ulong length = pageSize - (at % pageSize);

            if (length > size - done)
            {
                length = size - done;
            }

            nint source = MappedAt((nint)at);

            if (source != 0 && _memory.TryLocateCpu(source, out var chunk, out ulong offset))
            {
                Copy(chunk, offset, destination + done, length);
            }
            else if (source == 0 || Kernel32.ReadProcessMemory(process, source, destination + done, (nuint)length, &read) == 0 || read != (nuint)length)
            {
                return false;
            }

            done += length;
        }

        return true;
    }

    /// <summary>Bytes of a located page: from video memory (<see cref="XMemPageChunk.Heap"/>) with streaming loads, a plain read there runs at about 50 MB/s.</summary>
    private static void Copy(XMemPageChunk chunk, ulong offset, byte* destination, ulong length)
    {
        byte* source = (byte*)(chunk.Window + (nint)offset);

        if (chunk.Heap != 0)
        {
            WriteCombinedReads.Copy(source, destination, length);

            return;
        }

        Buffer.MemoryCopy(source, destination, length, length);
    }

    /// <summary>Whether any 64 KiB page of the range at console GPU address <paramref name="address"/> is mapped, at its CPU range or the address.</summary>
    public bool AnyMapped(ulong address, ulong size)
    {
        ulong pageSize = XMemPhysicalMemory.PageSize;

        for (ulong page = address / pageSize * pageSize; page < address + size; page += pageSize)
        {
            if (MappedAt((nint)page) != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>"CPU range 0x…: m of n pages mapped there, k at the address": where a texture's pages are mapped, for a log line.</summary>
    public string Describe(ulong address)
    {
        nint cpu = _memory.CpuAddress((nint)address);

        return $"CPU range 0x{cpu:x}, reserved {_memory.IsReserved(cpu)}, its first page mapped {_memory.IsMapped(cpu)}, at the address {_memory.IsMapped((nint)address)}";
    }

    /// <summary>Where the CPU reads the page holding <paramref name="address"/>: its CPU range when mapped there, else the address when its own range maps it; 0 for neither.</summary>
    private nint MappedAt(nint address)
    {
        nint cpu = _memory.CpuAddress(address);

        if (_memory.IsMapped(cpu))
        {
            return cpu;
        }

        if (cpu != address && _memory.IsMapped(address))
        {
            return address;
        }

        return 0;
    }

    private bool AllMapped(nint start, ulong size)
    {
        ulong pageSize = XMemPhysicalMemory.PageSize;
        ulong first = (ulong)start / pageSize * pageSize;

        for (ulong page = first; page < (ulong)start + size; page += pageSize)
        {
            if (!_memory.IsMapped((nint)page))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether every byte is committed and readable. An allocation committed in full with a readable protection answers
    /// at once (the game's heaps; it does not change protections inside them); anything else is walked with VirtualQuery,
    /// which costs milliseconds in a large allocation, and the game asks here per Map and per watched texture a frame.
    /// </summary>
    [HotPath]
    private static bool AllCommitted(nint start, ulong size)
    {
        if (MemoryRegionInformation.Query(start, out var region) && region.FullyCommittedPrivate && region.Holds(start, size)
            && region.AllocationProtect != 0 && (region.AllocationProtect & UnreadableProtection) == 0)
        {
            return true;
        }

        nint process = Kernel32.GetCurrentProcess();
        nint end = start + (nint)size;
        nint next = start;
        MemoryBasicInformation info;

        while (next < end)
        {
            if (Kernel32.VirtualQueryEx(process, next, &info, (nuint)sizeof(MemoryBasicInformation)) == 0)
            {
                return false;
            }

            if (info.State != Win32Constants.MemCommit || (info.Protect & UnreadableProtection) != 0)
            {
                return false;
            }

            next = info.BaseAddress + (nint)info.RegionSize;
        }

        return true;
    }
}
