// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Binding;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// <c>--bar-graphics-memory</c>: graphics memory the game commits as CPU write-combined with GPU access (its 2.2 GiB
/// graphics heap) lives in video memory the CPU writes through the resizable BAR (a GPU upload heap), mapped at the very
/// address the game gets, instead of system memory the GPU reads over PCIe. One copy, no syncing: the CPU writes land
/// in video memory, the GPU reads and writes it at video-memory speed (random loads 8 against 224 ms over 256 MiB on an
/// RTX 4090), and the game is not meant to read write-combined memory with the CPU (a CPU read of the mapping runs at
/// about 50 MB/s; our own texture fills use streaming loads, about 1.2 GB/s, <see cref="WriteCombinedReads"/>). The
/// mapping is steered onto the 4 GiB line the allocation would get by holding the rest of the address space around
/// CreateHeap (<see cref="AddressSpaceHolds"/>), which is when the driver maps it. Windows refuses the game's VirtualFree
/// and VirtualProtect there, as on memory imported in place. A heap that cannot be made or lands elsewhere leaves the
/// allocation to VirtualAlloc as before.
/// </summary>
internal sealed unsafe class BarHeapMemory : IDisposable
{
    /// <summary>Allocations under this stay system memory: the driver gives smaller heaps from a mapping it has, which cannot be steered.</summary>
    public const ulong MinimumBytes = 32UL << 20;

    /// <summary>ID3D12Device::CreateHeap, CreatePlacedResource; ID3D12Resource::Map, Unmap (d3d12.h).</summary>
    private const int CreateHeapSlot = 28;
    private const int CreatePlacedResourceSlot = 29;
    private const int MapSlot = 8;
    private const int UnmapSlot = 9;

    /// <summary>
    /// D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS, D3D12_HEAP_FLAG_ALLOW_WRITE_WATCH. (0x800 is CREATE_NOT_RESIDENT: a heap made
    /// with it lost the device at the GPU's first write into it.)
    /// </summary>
    private const int OnlyBuffers = 0xC0;
    private const int WriteWatch = 0x200;

    /// <summary>D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS, D3D12_TEXTURE_LAYOUT_ROW_MAJOR, D3D12_RESOURCE_STATE_COMMON.</summary>
    private const int UnorderedAccess = 0x4;
    private const int RowMajor = 1;
    private const int CommonState = 0;

    /// <summary>The heap's alignment and the unit its size is rounded to (D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT).</summary>
    private const ulong Alignment = 0x10000;

    private const int MebibyteShift = 20;

    /// <summary>Local video memory left to everything else when a heap moves there.</summary>
    private const ulong LocalHeadroom = 1UL << 30;

    /// <summary>PAGE_READWRITE | PAGE_WRITECOMBINE, as the game commits this memory.</summary>
    private const uint WriteCombinedReadWrite = 0x404;

    /// <summary>Copies touching a GPU upload heap logged in full.</summary>
    private const long LoggedCopies = 64;

    private static readonly Guid HeapIid = new("6b3b2502-6e51-45b3-90ee-9884265e8df3");
    private static readonly Guid ResourceIid = new("696442be-a72e-4059-bc79-5b5c98040fad");

    private readonly object _gate = new();
    private readonly Dictionary<nint, (nint Buffer, ulong Bytes)> _heaps = [];
    private readonly Func<nint> _device;
    private readonly LoaderLog _log;
    private long _bytes;
    private (nint Base, ulong Bytes)[] _ranges = [];
    private nint[] _buffers = [];
    private long _copies;
    private long _frontEndWrites;
    private long _indirectReads;
    private long _copiesInto;
    private long _namedWrites;
    private long _resolves;
    private BarHeapProbe? _probe;
    private int _ruleLogged;

    /// <summary><paramref name="device"/> gives the desktop device, making it when the game has not yet; 0 when there is none.</summary>
    public BarHeapMemory(Func<nint> device, LoaderLog log)
    {
        _device = device;
        _log = log;
    }

    /// <summary>Whether such memory lives in GPU upload heaps (<c>--bar-graphics-memory</c>).</summary>
    public static bool Enabled { get; set; }

    /// <summary>The bytes of an allocation that live in its heap (<c>--bar-graphics-memory-mib</c>), the rest system memory after it; 0 for all.</summary>
    public static ulong MostBytes { get; private set; }

    /// <summary>Sets <see cref="MostBytes"/> to <paramref name="mebibytes"/> MiB (<c>--bar-graphics-memory-mib</c>); 0 or less for all.</summary>
    public static void Limit(int mebibytes)
    {
        MostBytes = (ulong)Math.Max(0, mebibytes) << MebibyteShift;
    }

    /// <summary>The runtime's heaps, for the texture reads (<see cref="Contains"/>); null when off.</summary>
    public static BarHeapMemory? Active { get; private set; }

    /// <summary>Bytes of game memory in GPU upload heaps.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>Whether a heap of so many bytes fits the GPU's local memory; null for the budget's answer. Replaced in tests.</summary>
    public Func<ulong, bool>? Room { get; set; }

    /// <summary>Where a heap of so many bytes is to be mapped; null for a free 4 GiB line. Replaced in tests.</summary>
    public Func<ulong, nint>? Place { get; set; }

    /// <summary>Whether the device makes GPU upload heaps (D3D12 options 16). Replaced in tests.</summary>
    public Func<nint, bool> Supports { get; set; } = GpuUploadHeaps.Supported;

    /// <summary>Whether the device's adapter has unified memory (<see cref="AdapterMemory"/>): no video-memory home applies there. Replaced in tests.</summary>
    public Func<nint, bool> Unified { get; set; } = AdapterMemory.Unified;

    /// <summary>Makes this the active one when an option is on (<c>--bar-graphics-memory</c>, <c>--bar-pool-pieces</c>).</summary>
    public void Activate()
    {
        if (Enabled || XMemBarPages.Enabled)
        {
            Active = this;
        }
    }

    /// <summary>Ends this one's turn as the active one and its probe; the heaps stay, as the GPU may still reach them.</summary>
    public void Dispose()
    {
        _probe?.Dispose();

        if (ReferenceEquals(Active, this))
        {
            Active = null;
        }
    }

    /// <summary>The buffer over the heap mapped at <paramref name="allocation"/>, and its size; false for other memory.</summary>
    public bool TryGet(nint allocation, out nint buffer, out ulong bytes)
    {
        lock (_gate)
        {
            bool found = _heaps.TryGetValue(allocation, out var heap);
            (buffer, bytes) = heap;

            return found;
        }
    }

    /// <summary>Whether [<paramref name="address"/>, + <paramref name="bytes"/>) touches a GPU upload heap's mapping; no lock.</summary>
    [HotPath]
    public static bool Contains(nint address, ulong bytes)
    {
        var active = Active;

        if (active is null)
        {
            return false;
        }

        foreach (var (start, length) in Volatile.Read(ref active._ranges))
        {
            if ((ulong)address < (ulong)start + length && (ulong)address + bytes > (ulong)start)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A buffer copy the lists record: the first <see cref="LoggedCopies"/> that read or write a GPU upload heap's buffer
    /// are logged with both sides (an early device hang stoppedat such a copy), then their count at every power of two.
    /// </summary>
    [HotPath]
    public static void Copy(string kind, nint destination, ulong destinationOffset, nint source, ulong sourceOffset, ulong bytes)
    {
        var active = Active;

        if (active is null || (!active.IsBuffer(destination) && !active.IsBuffer(source)))
        {
            return;
        }

        long count = Interlocked.Increment(ref active._copies);

        if (count <= LoggedCopies || (count & (count - 1)) == 0)
        {
            active.LogCopy(count, kind, destination, destinationOffset, source, sourceOffset, bytes);
        }

        if (active.IsBuffer(destination))
        {
            Interlocked.Increment(ref active._copiesInto);
            active._probe?.Mimic(destination, destinationOffset, source, sourceOffset, bytes);
        }
    }

    /// <summary>A GPU write a list or a view names at record time ([<paramref name="address"/>, + <paramref name="bytes"/>), a console address): counted when it lands in a GPU upload heap.</summary>
    [HotPath]
    public static void NamedWrite(ulong address, ulong bytes)
    {
        var active = Active;

        // A write of unknown size counts where it starts.
        if (bytes == 0)
        {
            bytes = 1;
        }

        if (active is not null && address != 0 && Contains((nint)address, bytes))
        {
            Interlocked.Increment(ref active._namedWrites);
        }
    }

    /// <summary>A query resolve a list records into <paramref name="destination"/> (a desktop buffer): counted when that is a GPU upload heap's.</summary>
    [HotPath]
    public static void QueryResolve(nint destination)
    {
        var active = Active;

        if (active is not null && active.IsBuffer(destination))
        {
            Interlocked.Increment(ref active._resolves);
        }
    }

    /// <summary>Copies the lists recorded with a GPU upload heap as their destination.</summary>
    public static long CopiesInto => Read(a => Interlocked.Read(ref a._copiesInto));

    /// <summary>Bottom-of-pipe writes (WriteBufferImmediate) recorded into a GPU upload heap.</summary>
    public static long BottomOfPipeWritesInto => Read(a => Interlocked.Read(ref a._frontEndWrites));

    /// <summary>Query resolves recorded into a GPU upload heap.</summary>
    public static long QueryResolvesInto => Read(a => Interlocked.Read(ref a._resolves));

    /// <summary>
    /// Unordered-access views made over a GPU upload heap: the GPU writes named at record time that are no copy, no
    /// bottom-of-pipe write and no resolve (each of those is named once too).
    /// </summary>
    public static long ViewsOver => Math.Max(0, Read(a => Interlocked.Read(ref a._namedWrites)) - CopiesInto - BottomOfPipeWritesInto - QueryResolvesInto);

    /// <summary>"; GPU writes into them: ..." for the removal report; empty when off.</summary>
    public static string WriteSummary
    {
        get
        {
            if (Active is null)
            {
                return string.Empty;
            }

            string probe = string.Empty;

            if (BarHeapProbe.Enabled)
            {
                probe = $"; probe writes: {BarHeapProbe.Passed} completed, {BarHeapProbe.Failed} failed";
            }

            return $" (GPU writes recorded into them: {CopiesInto} copies, {BottomOfPipeWritesInto} bottom-of-pipe writes, {QueryResolvesInto} query resolves, {ViewsOver} unordered-access views{probe})";
        }
    }

    private static long Read(Func<BarHeapMemory, long> counter)
    {
        var active = Active;

        if (active is null)
        {
            return 0;
        }

        return counter(active);
    }

    /// <summary>
    /// A bottom-of-pipe write the lists record (WriteBufferImmediate, the GPU's front end): the first
    /// <see cref="LoggedCopies"/> into a GPU upload heap are logged with their offset there, then their count at every
    /// power of two (an early page fault was such a write, not translated at heap offset 0x4565f000).
    /// </summary>
    [HotPath]
    public static void FrontEndWrite(ulong address)
    {
        var active = Active;

        if (active is null || !Contains((nint)address, sizeof(uint)))
        {
            return;
        }

        long count = Interlocked.Increment(ref active._frontEndWrites);

        if (count <= LoggedCopies || (count & (count - 1)) == 0)
        {
            active.LogFrontEndWrite(count, address);
        }
    }

    private void LogFrontEndWrite(long count, ulong address)
    {
        _log.Info($"  [d3d12_xs] --bar-graphics-memory: bottom-of-pipe write {count} to 0x{address:x} (+0x{Offset(address):x} in its heap)");
    }

    /// <summary>
    /// An ExecuteIndirect's argument or count buffer the command processor reads from a GPU upload heap: the first
    /// <see cref="LoggedCopies"/> are logged with their offset there, then their count at every power of two.
    /// </summary>
    [HotPath]
    public static void IndirectRead(bool count, ulong address, ulong bytes)
    {
        var active = Active;

        if (active is null || address == 0 || bytes == 0 || !Contains((nint)address, bytes))
        {
            return;
        }

        long seen = Interlocked.Increment(ref active._indirectReads);

        if (seen <= LoggedCopies || (seen & (seen - 1)) == 0)
        {
            active.LogIndirectRead(seen, count, address, bytes);
        }
    }

    private void LogIndirectRead(long seen, bool count, ulong address, ulong bytes)
    {
        string what = count ? "count" : "arguments";
        _log.Info($"  [d3d12_xs] --bar-graphics-memory: ExecuteIndirect {seen} reads its {what} at 0x{address:x} (+0x{Offset(address):x} in its heap, 0x{bytes:x} bytes)");
    }

    private ulong Offset(ulong address)
    {
        foreach (var (start, length) in Volatile.Read(ref _ranges))
        {
            if (address >= (ulong)start && address < (ulong)start + length)
            {
                return address - (ulong)start;
            }
        }

        return address;
    }

    private void LogCopy(long count, string kind, nint destination, ulong destinationOffset, nint source, ulong sourceOffset, ulong bytes)
    {
        _log.Info($"  [d3d12_xs] --bar-graphics-memory: copy {count} ({kind}): 0x{bytes:x} bytes from 0x{source:x}+0x{sourceOffset:x}{Side(source)} to 0x{destination:x}+0x{destinationOffset:x}{Side(destination)}");
    }

    private string Side(nint resource)
    {
        if (IsBuffer(resource))
        {
            return " (the GPU upload heap)";
        }

        return string.Empty;
    }

    [HotPath]
    private bool IsBuffer(nint resource)
    {
        foreach (var buffer in Volatile.Read(ref _buffers))
        {
            if (buffer == resource)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <paramref name="size"/> zeroed bytes on a 4 GiB line in a GPU upload heap; 0 when the allocation is too small, there
    /// is no device or no GPU upload heaps, the driver refuses or its mapping lands elsewhere: the caller then allocates as
    /// before.
    /// </summary>
    public nint Allocate(nuint size)
    {
        if (size < MinimumBytes)
        {
            return 0;
        }

        ulong whole = ((ulong)size + Alignment - 1) & ~(Alignment - 1);
        ulong bytes = whole;

        // --bar-graphics-memory-mib: the first part only; the rest is system memory right after it.
        if (MostBytes != 0 && MostBytes < whole)
        {
            bytes = Math.Max(MinimumBytes, MostBytes & ~(Alignment - 1));
        }

        nint device = Usable(bytes);

        if (device == 0)
        {
            return 0;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();

        lock (_gate)
        {
            nint target = (Place ?? Target)(whole);

            if (target == 0)
            {
                _log.Warn($"[d3d12_xs] video-memory heap of {bytes >> MebibyteShift} MiB: no free 4 GiB line to place it on: system memory instead");

                return 0;
            }

            var held = AddressSpaceHolds.Take(target, bytes);
            int holds = held.Count;
            nint mapped = Create(device, bytes, out nint heap, out nint buffer);
            AddressSpaceHolds.Release(held);

            if (mapped != target || !Rest(target, bytes, whole))
            {
                Discard(mapped, buffer, heap, bytes, target, holds);

                return 0;
            }

            _heaps[target] = (buffer, bytes);
            Volatile.Write(ref _ranges, [.. _heaps.Select(h => (h.Key, h.Value.Bytes))]);
            Volatile.Write(ref _buffers, [.. _heaps.Values.Select(h => h.Buffer)]);
            Interlocked.Add(ref _bytes, (long)bytes);
            _probe ??= BarHeapProbe.Start(device, buffer, target, bytes, _log);
            _log.Info($"  [d3d12_xs] --bar-graphics-memory: {bytes >> MebibyteShift} of {whole >> MebibyteShift} MiB of write-combined graphics memory at 0x{target:x} live in video memory (a GPU upload heap mapped there; {holds} holds, {watch.ElapsedMilliseconds} ms; device 0x{device:x})");

            return target;
        }
    }

    /// <summary>
    /// <c>--bar-pool-pieces</c> (<see cref="XMemBarPages"/>): a GPU upload heap of <paramref name="bytes"/> at
    /// <paramref name="address"/>, which the caller has just freed: its mapping and the heap, or (0, 0) when the device
    /// cannot (<see cref="Usable"/>, logged) or the mapping lands elsewhere.
    /// </summary>
    public (nint Mapped, nint Heap) AllocateAt(nint address, ulong bytes)
    {
        nint device = 0;

        if (bytes >= MinimumBytes && bytes % Alignment == 0)
        {
            device = Usable(bytes);
        }

        if (device == 0)
        {
            return (0, 0);
        }

        lock (_gate)
        {
            var held = AddressSpaceHolds.Take(address, bytes);
            int holds = held.Count;
            nint mapped = Create(device, bytes, out nint heap, out nint buffer);
            AddressSpaceHolds.Release(held);

            if (mapped != address)
            {
                Discard(mapped, buffer, heap, bytes, address, holds);

                return (0, 0);
            }

            _heaps[address] = (buffer, bytes);
            Volatile.Write(ref _ranges, [.. _heaps.Select(h => (h.Key, h.Value.Bytes))]);
            Volatile.Write(ref _buffers, [.. _heaps.Values.Select(h => h.Buffer)]);
            Interlocked.Add(ref _bytes, (long)bytes);

            return (mapped, heap);
        }
    }

    /// <summary>
    /// The device for a heap of <paramref name="bytes"/>; 0, with a log line saying why the memory stays system memory,
    /// when there is no device, its adapter has unified memory, it has no GPU upload heaps (D3D12 options 16: no
    /// resizable BAR, or an older driver or Windows) or its local budget lacks the bytes and <see cref="LocalHeadroom"/>.
    /// The first answer for a device also logs which rule chose the home.
    /// </summary>
    private nint Usable(ulong bytes)
    {
        nint device = _device();

        if (device == 0)
        {
            _log.Warn($"[d3d12_xs] video-memory heap of {bytes >> MebibyteShift} MiB: no device: system memory instead");

            return 0;
        }

        if (Unified(device))
        {
            Rule("the adapter has unified memory, which the GPU reads as its own: game memory stays system memory in place");

            return 0;
        }

        if (!Supports(device))
        {
            _log.Warn($"[d3d12_xs] video-memory heap of {bytes >> MebibyteShift} MiB: the device has no GPU upload heaps (no resizable BAR, or an older driver or Windows): system memory instead");

            return 0;
        }

        if (!(Room ?? (b => LocalRoom(device, b)))(bytes))
        {
            _log.Warn($"[d3d12_xs] video-memory heap of {bytes >> MebibyteShift} MiB: it does not fit the GPU's local budget with 1 GiB to spare: system memory instead");

            return 0;
        }

        Rule("a discrete adapter with GPU upload heaps: write-combined graphics memory the game commits lives in video memory the CPU writes through the BAR");

        return device;
    }

    /// <summary>Logs, once, the rule that chose the homes of game memory on this device.</summary>
    private void Rule(string text)
    {
        if (Interlocked.Exchange(ref _ruleLogged, 1) == 0)
        {
            _log.Info($"  [d3d12_xs] memory homes: {text}");
        }
    }

    /// <summary>Whether the GPU's local budget has <paramref name="bytes"/> and <see cref="LocalHeadroom"/> left; true when it cannot be read.</summary>
    private bool LocalRoom(nint device, ulong bytes)
    {
        using var budget = GpuMemoryBudget.Open(device, _log);

        if (budget is null || !budget.TryReadLocal(out ulong total, out ulong usage))
        {
            return true;
        }

        _log.Detail($"  [d3d12_xs] video-memory heap of {bytes >> MebibyteShift} MiB: {usage >> MebibyteShift} of {total >> MebibyteShift} MiB of the GPU's local budget used");

        return usage + bytes + LocalHeadroom <= total;
    }

    /// <summary>With <see cref="MostBytes"/>: the allocation's bytes past the heap, committed right after it as before; true when there are none.</summary>
    private bool Rest(nint target, ulong bytes, ulong whole)
    {
        if (bytes >= whole)
        {
            return true;
        }

        nint rest = target + (nint)bytes;
        nint made = Kernel32.VirtualAlloc(rest, (nuint)(whole - bytes), Win32Constants.MemReserve | Win32Constants.MemCommit, WriteCombinedReadWrite);

        if (made != rest)
        {
            _log.Warn($"[d3d12_xs] --bar-graphics-memory-mib: the rest of the allocation (0x{whole - bytes:x} bytes at 0x{rest:x}) could not be committed: system memory instead");

            return false;
        }

        return true;
    }

    /// <summary>The place the plain allocation would get: a 4 GiB line, reserved and freed again at once.</summary>
    private static nint Target(ulong bytes)
    {
        nint process = Kernel32.GetCurrentProcess();
        nint target = AlignedReservations.Allocate(process, (nuint)bytes, Win32Constants.MemReserve, Win32Constants.PageNoAccess);

        if (target == 0 || Kernel32.VirtualFree(target, 0, Win32Constants.MemRelease) == 0)
        {
            return 0;
        }

        return target;
    }

    private void Discard(nint mapped, nint buffer, nint heap, ulong bytes, nint target, int holds)
    {
        if (mapped != 0)
        {
            ((delegate* unmanaged<nint, uint, void*, void>)ComObject.Slot(buffer, UnmapSlot))(buffer, 0, null);
        }

        if (mapped != 0 && mapped != target)
        {
            _log.Warn($"[d3d12_xs] --bar-graphics-memory: the heap of 0x{bytes:x} bytes was mapped at 0x{mapped:x}, not 0x{target:x} ({holds} holds): system memory instead");
        }

        if (buffer != 0)
        {
            ComObject.Release(buffer);
        }

        if (heap != 0)
        {
            ComObject.Release(heap);
        }
    }

    /// <summary>The heap, its buffer and the buffer's CPU mapping; 0 when a step fails.</summary>
    private nint Create(nint device, ulong bytes, out nint heap, out nint buffer)
    {
        buffer = 0;
        var description = new HeapDescription
        {
            SizeInBytes = bytes,
            Properties = new HeapProperties { Type = GpuUploadHeaps.GpuUpload, CreationNodeMask = 1, VisibleNodeMask = 1 },
            Alignment = Alignment,
            Flags = OnlyBuffers | WriteWatch,
        };
        Guid heapIid = HeapIid;
        nint created = 0;
        var createHeap = (delegate* unmanaged<nint, HeapDescription*, Guid*, nint*, int>)ComObject.Slot(device, CreateHeapSlot);
        int hr = createHeap(device, &description, &heapIid, &created);

        // Write-watched where the driver allows it, so the CPU's writes to the game's mapped textures there can be asked for.
        if (HResult.Failed(hr))
        {
            description.Flags = OnlyBuffers;
            hr = createHeap(device, &description, &heapIid, &created);
        }

        heap = created;

        if (HResult.Failed(hr))
        {
            _log.Warn($"[d3d12_xs] --bar-graphics-memory: no GPU upload heap of 0x{bytes:x} bytes: {HResult.Format(hr)}");

            return 0;
        }

        return PlaceAndMap(device, heap, bytes, out buffer);
    }

    private nint PlaceAndMap(nint device, nint heap, ulong bytes, out nint buffer)
    {
        var description = new ResourceDescription { Dimension = ResourceDescription.BufferDimension, Width = bytes, Height = 1, DepthOrArraySize = 1, MipLevels = 1, SampleCount = 1, Layout = RowMajor, Flags = UnorderedAccess };
        Guid resourceIid = ResourceIid;
        nint placed = 0;
        var create = (delegate* unmanaged<nint, nint, ulong, ResourceDescription*, int, void*, Guid*, nint*, int>)ComObject.Slot(device, CreatePlacedResourceSlot);
        int hr = create(device, heap, 0, &description, CommonState, null, &resourceIid, &placed);
        buffer = placed;

        if (HResult.Failed(hr))
        {
            _log.Warn($"[d3d12_xs] --bar-graphics-memory: no buffer over the heap of 0x{bytes:x} bytes: {HResult.Format(hr)}");

            return 0;
        }

        nint mapped = 0;
        hr = ((delegate* unmanaged<nint, uint, void*, nint*, int>)ComObject.Slot(placed, MapSlot))(placed, 0, null, &mapped);

        if (HResult.Failed(hr))
        {
            _log.Warn($"[d3d12_xs] --bar-graphics-memory: the heap of 0x{bytes:x} bytes does not map: {HResult.Format(hr)}");

            return 0;
        }

        return mapped;
    }

    /// <summary>D3D12_HEAP_DESC (d3d12.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct HeapDescription
    {
        public ulong SizeInBytes;
        public HeapProperties Properties;
        public ulong Alignment;
        public int Flags;
    }
}
