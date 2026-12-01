// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.States;
using FiveStar.Loader.Shims.Xg;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Desktop textures for console memory (docs/gpu-resources.md): created for slot 133 or for a slot-70 view, registered
/// by address, and filled from the game's bytes through their XG layout at creation and whenever a refresh finds the
/// bytes changed. GPU-written textures (render target, depth-stencil, UAV) are never filled from memory.
/// </summary>
internal sealed unsafe class GpuTextures : IDisposable
{
    /// <summary>IUnknown::AddRef and ID3D12Device::CreateCommittedResource (d3d12.h).</summary>
    private const int AddRefSlot = 1;
    private const int DesktopCreateCommittedResourceSlot = 27;

    /// <summary>D3D12_HEAP_TYPE_DEFAULT and D3D12_HEAP_FLAG_NONE.</summary>
    private const int DefaultHeapType = 1;
    private const int NoHeapFlags = 0;

    /// <summary>D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | ALLOW_DEPTH_STENCIL | ALLOW_UNORDERED_ACCESS: the GPU writes the texture.</summary>
    private const int GpuWrittenFlags = 0x7;

    /// <summary>D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE | NON_PIXEL_SHADER_RESOURCE, where a texture made for a view rests.</summary>
    private const int ShaderResourceState = 0xC0;

    /// <summary>Failed fills logged one by one; the counters count them all.</summary>
    private const long LoggedFailures = 8;

    /// <summary>The null views of retired textures (<see cref="NullViews"/>).</summary>
    private const int NullViewDwords = 10;
    private const int NullViewFormat = 28;
    private const int DefaultComponentMapping = 0x1688;
    private const int FormatDword = 0;
    private const int DimensionDword = 1;
    private const int MappingDword = 2;
    private const int UnionDword = 4;
    private const int ArraySizeDword = 3;

    /// <summary>D3D12_SRV_DIMENSION values (d3d12.h).</summary>
    private const int SrvTexture1D = 2;
    private const int SrvTexture1DArray = 3;
    private const int SrvTexture2D = 4;
    private const int SrvTexture2DArray = 5;
    private const int SrvTexture2DMs = 6;
    private const int SrvTextureCubeArray = 10;

    private const double BytesPerGigabyte = 1UL << 30;

    private static readonly Guid ResourceIid = new("696442be-a72e-4059-bc79-5b5c98040fad");

    [ThreadStatic]
    private static byte* _kernelCopy;

    [ThreadStatic]
    private static nuint _kernelCopyBytes;

    /// <summary>When this thread's refresh began reading memory (<see cref="TextureRefreshStats"/>).</summary>
    [ThreadStatic]
    private static long _readStart;

    private readonly object _watchGate = new();
    private readonly GameMemorySource _source;
    private readonly DesktopResourceDescriptions _descriptions;
    private readonly LoaderLog _log;
    private GpuTexture[] _watched = [];
    private long _unreadableLogged;
    private long _unmappedViewBytes;
    private long _registered;
    private nint _device;
    private long _checkedFrame = -1;

    public GpuTextures(GameMemorySource source, DesktopResourceDescriptions descriptions, LoaderLog log)
    {
        _source = source;
        _descriptions = descriptions;
        _log = log;
        Writes = new TextureRefreshWorker(this, source);
        Conversion = new TextureConversion(this, source.Memory, log);
        ReleasedViews = new ReleasedTextureViews(Views, Counters, log);

        Registry.Releasing = Released;
        Registry.Referenced = Referenced;
        Registry.Retiring = NullViews;
        Registry.Unviewing = Unviewing;
        Registry.Held = texture => Views.Of(texture).Count > 0;

        Detiles = new GpuDetiles(this, log);
        Deferrals = new DeferredViewWrites(Views.Deferred, source, Counters, log, () => Volatile.Read(ref _checkedFrame));
    }

    /// <summary>The views left null until their memory is mapped, and their writing then (<see cref="DeferredViewWrites"/>).</summary>
    public DeferredViewWrites Deferrals { get; }

    /// <summary>The textures registered so far: a texture's <see cref="GpuTexture.Order"/> is its count.</summary>
    public long Registered => Interlocked.Read(ref _registered);

    /// <summary>Which textures are converted once and which are polled (<c>--texture-convert-once</c>).</summary>
    public TextureConversion Conversion { get; }

    /// <summary>The CPU-mapped textures that change every frame, detiled on the GPU from game memory (<c>--no-gpu-detile</c> turns it off).</summary>
    public GpuDetiles Detiles { get; }

    /// <summary>The views of textures about to be released, written again first (<see cref="ReleasedTextureViews"/>).</summary>
    public ReleasedTextureViews ReleasedViews { get; }

    public GpuTextureRegistry Registry { get; } = GpuTextureRegistry.OfQueues();

    /// <summary>The game's memory the textures are filled from.</summary>
    internal GameMemorySource Source => _source;

    public GpuResourceCounters Counters { get; } = new();

    public GpuTextureUploader Uploader { get; } = new();

    /// <summary>The descriptor handles holding a view of each registered texture (<see cref="TextureViewHandles"/>).</summary>
    public TextureViewHandles Views { get; } = new();

    /// <summary>The shared heaps of placed read-only textures.</summary>
    public PlacedTextureHeaps Placed { get; } = new();

    /// <summary>
    /// Slot 133: the desktop texture for <paramref name="address"/> in its home state <paramref name="state"/>
    /// (<see cref="ResourceStates.Home"/> of <paramref name="initialLayout"/>), registered and, unless GPU-written,
    /// filled from memory. Returns the HRESULT; <paramref name="desktop"/> is the caller's reference.
    /// </summary>
    public int CreatePlaced(nint device, ulong address, ResourceDescription* description, int initialLayout, void* clear, out nint desktop, out int state)
    {
        var desc = _descriptions.ToDesktop(device, description);
        state = ResourceStates.Home(desc.Dimension, desc.Flags, BarrierLayouts.ToState(initialLayout));
        byte* clearCopy = stackalloc byte[DepthViewDescriptions.ClearValueSize];
        bool readOnly = (description->Flags & GpuWrittenFlags) == 0;
        int hr = CreateTexture(device, &desc, state, DepthViewDescriptions.ClearValue(clear, clearCopy, desc.Format), readOnly, out desktop);
        TypelessTargets.NoteMade(desktop, description->Format, desc.Format);

        Counters.Add(GpuResourceEvent.PlacedTexture);

        if (HResult.Failed(hr))
        {
            return hr;
        }

        bool gpuWritten = (description->Flags & GpuWrittenFlags) != 0;
        var texture = Register(address, description, desktop, desc.Format, state, gpuWritten);
        Conversion.BeforeRead(texture);
        FillMade(device, texture, forView: false);
        ReadOnlyTextureUses.Made(readOnly, state);

        return hr;
    }

    /// <summary>
    /// A read-only texture made for a slot-70 view of <paramref name="viewFormat"/> over readable memory; null when the
    /// memory is not readable or the desktop refuses the desc.
    /// </summary>
    public GpuTexture? CreateForView(nint device, ulong address, ResourceDescription* description, int viewFormat)
    {
        return CreateForView(device, address, description, viewFormat, later: false, out _);
    }

    /// <summary>
    /// As <see cref="CreateForView(nint, ulong, ResourceDescription*, int)"/>; <paramref name="deferred"/> is the bytes the
    /// texture would span when it was not made only because no page of them is mapped and such textures are at their
    /// budget (the view waits for a page, <see cref="DeferredTextureViews"/>), else 0. With <paramref name="later"/> (a
    /// view written at a submission, not in the game's call) the texture holds zeros and the refresh worker reads its
    /// memory, as for a texture whose pages were just mapped.
    /// </summary>
    public GpuTexture? CreateForView(nint device, ulong address, ResourceDescription* description, int viewFormat, bool later, out ulong deferred)
    {
        XgLayoutBuilder.Build(ToXg(description), out var layout);
        Shrink(device, address);
        deferred = 0;

        // A view over an XMem reservation gets its texture even before the pages are mapped: the game streams them in
        // later, and a null descriptor made now would stay null (hundreds of null views of 4x4 to 1024x1024
        // BC textures). Mapping the pages marks the texture written and the next submission fills it.
        long charge = 0;

        if (_source.Find(address, layout.Size) == null)
        {
            charge = Unreadable(address, layout.Size, ref deferred);
        }

        if (charge < 0)
        {
            return null;
        }

        // Read-only: without the GPU-written flags, so a render-target format keeps its own bytes (no substitute).
        var readOnly = *description;
        readOnly.Flags &= ~GpuWrittenFlags;
        var desc = _descriptions.ToDesktop(device, &readOnly);
        desc.Format = ViewFormats.ForTexture(desc.Format, viewFormat);

        if (HResult.Failed(CreateTexture(device, &desc, ShaderResourceState, null, readOnly: true, out nint desktop)))
        {
            Interlocked.Add(ref _unmappedViewBytes, -charge);

            return null;
        }

        var texture = Register(address, description, desktop, desc.Format, ShaderResourceState, false);
        ComObject.Release(desktop);

        // Counted as over unmapped memory (the summary; retired once no view record names it).
        if (charge > 0)
        {
            texture.UnmappedCharge = charge;
            Registry.Unmapped(address, layout.Size);
            Counters.Add(GpuResourceEvent.ViewCreatedUnmapped);
        }

        Conversion.BeforeRead(texture);

        if (later)
        {
            FillLater(device, texture);
        }
        else
        {
            FillMade(device, texture, forView: true);
        }

        return texture;
    }

    /// <summary>
    /// A texture made at a submission for a view that waited for its memory: zeros now, and every page marked for the
    /// refresh worker, which fills it as it fills a texture whose pages were just mapped. Filled here, the views of a
    /// load that wait at once would be detiled and uploaded one after another on the submitting thread.
    /// </summary>
    private void FillLater(nint device, GpuTexture texture)
    {
        TextureCreationFills.Creating(forView: true, () => ZeroIfUnfilled(device, texture));
        texture.MarkPages(0, texture.Size);
        texture.MarkCause(TextureRefreshCauses.Reported);
        Writes.Add(texture);
    }

    /// <summary>
    /// The bytes a texture of <paramref name="size"/> for a view at <paramref name="address"/>, whose memory is not all
    /// readable, counts as over unmapped memory (0 with a page mapped); -1 when it cannot be made: memory outside the
    /// XMem reservations, or, with <paramref name="deferred"/> set to its size, such textures are at their budget.
    /// </summary>
    private long Unreadable(ulong address, ulong size, ref ulong deferred)
    {
        if (!_source.InReservation(address))
        {
            return -1;
        }

        long charge = UnmappedCharge(address, size);

        if (charge < 0)
        {
            deferred = size;
        }

        return charge;
    }

    /// <summary>
    /// The fill of a texture just made, for a view (<paramref name="forView"/>) or placed by the game: from memory, or
    /// zeros when nothing was readable (<see cref="TextureCreationFills"/>).
    /// </summary>
    private void FillMade(nint device, GpuTexture texture, bool forView)
    {
        TextureCreationFills.Creating(forView, () =>
        {
            Refresh(device, texture);
            ZeroIfUnfilled(device, texture);
        });
    }

    /// <summary>
    /// A slot-70 view of the registered <paramref name="texture"/>: its memory may have new bytes the game wrote with the
    /// CPU (nothing tells us of those), so all its pages are checked, but by the refresh worker against the per-page
    /// hashes, before the next submission (which reads the view) and at most once a frame. A CPU-mapped texture is
    /// checked every frame anyway. Before this each of one boot's ~16k resolved views read and hashed the whole texture on
    /// the game's thread.
    /// </summary>
    public void RefreshForView(GpuTexture texture)
    {
        if (texture.GpuWritten || texture.CopiedInto || texture.Watched || texture.Layout.PlaneCount != 1)
        {
            return;
        }

        // Converted once: its writes are reported or guarded, so a view has nothing to check.
        if (texture.Converted)
        {
            Counters.Add(GpuResourceEvent.ViewCheckConverted);

            return;
        }

        long frame = Volatile.Read(ref _checkedFrame);

        if (texture.UploadedHash != 0 && Interlocked.Exchange(ref texture.ViewCheckedFrame, frame) == frame)
        {
            Counters.Add(GpuResourceEvent.ViewCheckSkipped);

            return;
        }

        texture.MarkPages(0, texture.Size);
        texture.MarkCause(TextureRefreshCauses.View);
        Writes.Add(texture);
        Counters.Add(GpuResourceEvent.ViewCheckQueued);
    }

    /// <summary>
    /// The bytes of textures made for views over reserved memory no page of which is mapped yet. Nothing releases such
    /// a texture until another takes its range, and the game makes views over memory it never maps: One boot made 226,732 of
    /// them and its private bytes passed the working-set guard (22 GB write-combined). Default 1 GiB; past it such a
    /// view is a null descriptor until a page under it is mapped (<see cref="DeferredTextureViews"/>). Textures over
    /// memory with a page mapped do not count.
    /// </summary>
    public static long UnmappedViewBudget { get; set; } = DefaultUnmappedViewBudget;

    /// <summary>The default <see cref="UnmappedViewBudget"/>: 1 GiB.</summary>
    public const long DefaultUnmappedViewBudget = 1L << 30;

    /// <summary>
    /// The bytes a texture of <paramref name="size"/> for a view at <paramref name="address"/> counts against
    /// <see cref="UnmappedViewBudget"/>: 0 when a page of its memory is mapped; when none is, its size (at least one
    /// 64 KiB placement) while the live ones stay within the budget, else -1 (no texture: a null view).
    /// </summary>
    private long UnmappedCharge(ulong address, ulong size)
    {
        if (_source.AnyMapped(address, size))
        {
            return 0;
        }

        long bytes = (long)Math.Max(size, GpuTexture.PageBytes);

        if (Interlocked.Add(ref _unmappedViewBytes, bytes) <= UnmappedViewBudget)
        {
            return bytes;
        }

        Interlocked.Add(ref _unmappedViewBytes, -bytes);
        Counters.Add(GpuResourceEvent.ViewUnmappedOverBudget);

        return -1;
    }

    /// <summary>
    /// <paramref name="texture"/> no longer counts against <see cref="UnmappedViewBudget"/>: a page under it was mapped,
    /// or it is released. The budget used to count every texture so made for good (one boot made 134k and released 139k).
    /// </summary>
    /// <summary>A texture is released: it no longer counts against the budget, and its views are forgotten.</summary>
    private void Released(GpuTexture texture)
    {
        Refund(texture);
        ReleasedViews.Released(texture);
        Views.Drop(texture);
    }

    /// <summary>Textures about to be released: their views still held are written again; those that had any.</summary>
    private List<GpuTexture> Unviewing(IReadOnlyList<GpuTexture> textures)
    {
        return ReleasedViews.Rewrite(Volatile.Read(ref _device), textures, Registry.Find);
    }

    private void Refund(GpuTexture texture)
    {
        long charge = Interlocked.Exchange(ref texture.UnmappedCharge, 0);

        if (charge > 0)
        {
            Interlocked.Add(ref _unmappedViewBytes, -charge);
        }
    }

    /// <summary>
    /// Whether a program can read <paramref name="texture"/>: a view record of the window names the heap index of one of
    /// its views in the shader-visible heap (<see cref="Binding.WindowRecordIndices.Referenced"/>). Before the window
    /// exists, or while the heap is not mirrored into it (a descriptor ring), every texture counts as read.
    /// </summary>
    private bool Referenced(GpuTexture texture)
    {
        var d3d12 = ShimContext.ActiveRuntime?.D3D12X;
        var heap = d3d12?.DescriptorHeaps.Views;

        if (d3d12 is null || heap is null || !heap.Mirrored || d3d12.Bindings.Window.ViewHeap == 0)
        {
            return true;
        }

        nint start = Binding.DesktopCalls.HeapCpuStart(d3d12.Bindings.Window.ViewHeap);
        var records = d3d12.Bindings.Window.Records;

        foreach (var (handle, _) in Views.Of(texture))
        {
            ulong offset = (ulong)(handle - start);

            if (handle >= start && records.Referenced((uint)(offset / heap.Increment)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The views still held of textures retired over unmapped memory become null views of the same dimension, so a
    /// record that names one later reads zeros (as the console reads unmapped memory), never a released texture.
    /// </summary>
    private void NullViews(IReadOnlyList<GpuTexture> textures)
    {
        nint device = Volatile.Read(ref _device);

        if (device == 0)
        {
            return;
        }

        int* desc = stackalloc int[NullViewDwords];

        foreach (var texture in textures)
        {
            foreach (var (handle, view) in Views.Views(texture))
            {
                ReleasedTextureViews.NullDescription(desc, view.Unordered, view.Dimension);
                ReleasedTextureViews.Create(device, view.Unordered, 0, desc, true, handle);
                Views.Forget(handle);
                Counters.Add(GpuResourceEvent.ViewNulled);
            }
        }
    }

    /// <summary>A D3D12_SHADER_RESOURCE_VIEW_DESC of a null view in R8G8B8A8_UNORM of SRV <paramref name="dimension"/>: one mip, one slice or cube.</summary>
    internal static void NullViewDescription(int* desc, int dimension)
    {
        new Span<int>(desc, NullViewDwords).Clear();
        desc[FormatDword] = NullViewFormat;
        desc[DimensionDword] = SrvTexture2D;
        desc[MappingDword] = DefaultComponentMapping;

        if (dimension is >= SrvTexture1D and <= SrvTextureCubeArray)
        {
            desc[DimensionDword] = dimension;
        }

        // The union from dword 4: MostDetailedMip then MipLevels (a multisampled array's FirstArraySlice then ArraySize; a
        // multisampled 2D view has no fields), then FirstArraySlice and ArraySize of 1D/2D arrays, a cube array's NumCubes.
        if (desc[DimensionDword] != SrvTexture2DMs)
        {
            desc[UnionDword + 1] = 1;
        }

        if (desc[DimensionDword] is SrvTexture1DArray or SrvTexture2DArray or SrvTextureCubeArray)
        {
            desc[UnionDword + ArraySizeDword] = 1;
        }
    }

    /// <summary>
    /// A texture made for a view is placed inside a read-only one that starts before <paramref name="address"/> and whose
    /// views are held: the game gave that one's large levels up (it streams them out and packs the next texture there),
    /// so it keeps the levels before the address in a smaller texture, which its views are written over when it is
    /// released (<see cref="ReleasedTextureViews"/>). The new one used to retire it and its views went null: the
    /// albedo read 0.
    /// </summary>
    private void Shrink(nint device, ulong address)
    {
        var before = Registry.Find(address);

        if (before is null || before.Address >= address || before.GpuWritten || before.Watched || before.Layout.PlaneCount != 1 || Views.Of(before).Count == 0)
        {
            return;
        }

        var smaller = before.Console;

        if (ResidentLevels.Fit(ref smaller, address - before.Address) && CreateForView(device, before.Address, &smaller, before.DesktopFormat) is not null)
        {
            Counters.Add(GpuResourceEvent.TextureShrunk);
        }
    }

    /// <summary>
    /// The bytes from <paramref name="address"/> to the first read-only texture whose views are held that starts inside
    /// the range a texture of <paramref name="description"/> would take there; 0 when none does.
    /// </summary>
    public ulong RoomAt(ulong address, ResourceDescription* description)
    {
        XgLayoutBuilder.Build(ToXg(description), out var layout);

        // A view waiting for its memory holds its range as a texture with views does.
        ulong next = Views.Deferred.FirstInside(address, layout.Size);

        foreach (var entry in Registry.Overlapping(address, layout.Size))
        {
            if (entry.Address > address && !entry.GpuWritten && Views.Of(entry).Count > 0 && (next == 0 || entry.Address < next))
            {
                return entry.Address - address;
            }
        }

        if (next != 0)
        {
            return next - address;
        }

        return 0;
    }

    /// <summary>The bytes of <paramref name="texture"/>'s memory that are not 0 now, read through the kernel; -1 when it is not all readable.</summary>
    public long NonZeroBytes(GpuTexture texture)
    {
        byte* source = _source.Find(texture.Address, texture.Size);

        if (source == null || (source = ReadThroughKernel(source, texture.Size)) == null)
        {
            return -1;
        }

        var bytes = new ReadOnlySpan<byte>(source, checked((int)texture.Size));

        return bytes.Length - bytes.Count((byte)0);
    }

    /// <summary>The bytes of live textures made for views over memory with no page mapped (<see cref="UnmappedViewBudget"/>).</summary>
    public long UnmappedViewBytes => Interlocked.Read(ref _unmappedViewBytes);

    /// <summary>"views' textures over memory never mapped X GB of Y, deferred views: ..., upload buffers Z GB": the memory this class holds besides the registered textures, and the views that wait for theirs.</summary>
    public string MemorySummary => FormattableString.Invariant($"views' textures over memory never mapped {UnmappedViewBytes / BytesPerGigabyte:F2} GB of {UnmappedViewBudget / BytesPerGigabyte:F2}, {Deferrals.Summary}, upload buffers {Uploader.StagingBytes / BytesPerGigabyte:F2} GB ({Uploader.StagingPeakBytes / BytesPerGigabyte:F2} GB at their peak)");

    /// <summary>
    /// A read-only texture its first refresh did not fill (its memory not mapped or not readable yet) is filled with zeros:
    /// a placed texture takes a range of a shared heap that an earlier texture used, and D3D12 does not clear it, so it
    /// read the old texture's bytes. Since the heaps went back and were reused more (9480a6f), one boot drew full-screen
    /// green and red stripes behind the credits. A committed texture is zero already; the zeros cost one upload.
    /// </summary>
    private void ZeroIfUnfilled(nint device, GpuTexture texture)
    {
        if (texture.GpuWritten || texture.Layout.PlaneCount != 1 || !PlacedTextureHeaps.Enabled)
        {
            return;
        }

        lock (texture.RefreshGate)
        {
            if (texture.UploadedHash != 0)
            {
                return;
            }

            _readStart = System.Diagnostics.Stopwatch.GetTimestamp();
            Counters.Add(GpuResourceEvent.UploadZeros);

            // From the zero buffer on the GPU: nothing to read, hash or detile.
            if (Uploader.UploadZeros(device, texture))
            {
                Uploaded(texture, TextureCreationFills.ZeroPages(texture), _readStart, uploaded: true);

                return;
            }

            byte* zeros = KernelCopy(texture.Size);
            new Span<byte>(zeros, checked((int)texture.Size)).Clear();
            Fill(device, texture, zeros);
        }
    }

    /// <summary>Fills <paramref name="texture"/> from memory when it is not GPU-written, its memory is readable and its bytes changed.</summary>
    public void Refresh(nint device, GpuTexture texture)
    {
        if (texture.GpuWritten || texture.Layout.PlaneCount != 1)
        {
            return;
        }

        if (texture.CopiedInto)
        {
            Counters.Add(GpuResourceEvent.UploadKeptCopy);

            return;
        }

        Refresh(device, texture, throughKernel: texture.Watched);
    }

    /// <summary>
    /// As <see cref="Refresh(nint, GpuTexture)"/>, reading the bytes through the kernel when <paramref name="throughKernel"/>
    /// (memory another thread may unmap meanwhile).
    /// </summary>
    private void Refresh(nint device, GpuTexture texture, bool throughKernel)
    {
        // One refresh of a texture at a time: the refresh worker and a view's refresh would race on its page hashes.
        lock (texture.RefreshGate)
        {
            RefreshLocked(device, texture, throughKernel);
        }
    }

    private void RefreshLocked(nint device, GpuTexture texture, bool throughKernel)
    {
        _readStart = System.Diagnostics.Stopwatch.GetTimestamp();
        byte* source = _source.Find(texture.Address, texture.Size);

        if (source == null)
        {
            Gathered(device, texture);

            return;
        }

        // In video memory the CPU reads through the BAR (--bar-graphics-memory): a plain read runs at about 50 MB/s.
        if (BarHeapMemory.Contains((nint)source, texture.Size))
        {
            byte* copy = KernelCopy(texture.Size);
            WriteCombinedReads.Copy(source, copy, texture.Size);
            Fill(device, texture, copy);

            return;
        }

        // A watched texture's memory can be unmapped by another thread while it is read every frame: a plain read
        // faulted (an AccessViolation the guard cannot catch, boot v3), so its bytes are copied through the kernel first.
        if (throughKernel)
        {
            source = ReadThroughKernel(source, texture.Size);

            if (source == null)
            {
                return;
            }
        }

        Fill(device, texture, source);
    }

    /// <summary>
    /// A texture in an XMem reservation whose pages are not all mapped at its CPU address: filled from the pages mapped
    /// anywhere (the CPU range or the GPU-only alias), zeros for the rest (<see cref="GameMemorySource.Gather"/>). One boot's
    /// streamed material textures were never readable as a whole (UploadUnreadable 32,415 after 28,366 refreshes):
    /// a streamed texture has its pages mapped as its mips arrive, and the whole-range read refused it every time.
    /// </summary>
    private void Gathered(nint device, GpuTexture texture)
    {
        if (!_source.InReservation(texture.Address))
        {
            Counters.Add(GpuResourceEvent.UploadUnreadable);

            return;
        }

        byte* copy = KernelCopy(texture.Size);

        if (_source.Gather(texture.Address, texture.Size, copy) == 0)
        {
            Counters.Add(GpuResourceEvent.UploadUnreadable);
            NoteUnreadable(texture);

            return;
        }

        Counters.Add(GpuResourceEvent.UploadGathered);
        Fill(device, texture, copy);
    }

    /// <summary>The first textures no page of which is mapped anywhere, logged with their CPU range: where their texels are not.</summary>
    private void NoteUnreadable(GpuTexture texture)
    {
        if (Interlocked.Increment(ref _unreadableLogged) <= LoggedFailures)
        {
            _log.Info($"  [d3d12_xs] texture at 0x{texture.Address:x} (0x{texture.Size:x} bytes, format {texture.DesktopFormat}): no page of it is mapped, at its address or its CPU range ({_source.Describe(texture.Address)}); left as it was");
        }
    }

    /// <summary>
    /// Uploads the whole texture from <paramref name="source"/> unless its bytes are the ones last uploaded; the hash is
    /// kept per page (<see cref="GpuTexture.PageHashes"/>), so a later write refreshes only what it changed
    /// (<see cref="TextureRefreshWorker"/>).
    /// </summary>
    private void Fill(nint device, GpuTexture texture, byte* source)
    {
        var pages = TextureRefreshWorker.HashPages(texture, source);
        ulong hash = TextureRefreshWorker.Combined(pages);
        TextureRefreshStats.AddRead(_readStart, texture.Size);

        if (hash == texture.UploadedHash)
        {
            Counters.Add(GpuResourceEvent.UploadSkipped);

            return;
        }

        // Memory nothing has written yet (all zero): from the zero buffer on the GPU, without the detile and the upload buffer.
        long upload = System.Diagnostics.Stopwatch.GetTimestamp();
        bool uploaded = (TextureCreationFills.AllZero(texture, pages) && Uploader.UploadZeros(device, texture)) || Uploader.Upload(device, texture, source);

        if (!Uploaded(texture, pages, upload, uploaded))
        {
            ReportFailure(texture);
        }
    }

    /// <summary>
    /// After a whole fill of <paramref name="texture"/> with page hashes <paramref name="pages"/> whose upload began at
    /// <paramref name="start"/>: counted, and when it was submitted the hashes are kept. Passes <paramref name="uploaded"/> on.
    /// </summary>
    private bool Uploaded(GpuTexture texture, ulong[] pages, long start, bool uploaded)
    {
        TextureRefreshStats.AddUpload(start, texture.Size);
        TextureUploadProfile.Filled(_readStart, texture.Size);
        TextureRefreshCauses.Whole(texture.Size);

        if (!uploaded)
        {
            return false;
        }

        texture.PageHashes = pages;
        texture.UploadedHash = TextureRefreshWorker.Combined(pages);
        Counters.Add(GpuResourceEvent.Upload);
        TextureCreationFills.Again(texture);
        TextureCreationFills.Filled(texture, pages);

        return true;
    }

    /// <summary>Counts and logs (the first eight of each) an upload <see cref="Uploader"/> did not make.</summary>
    internal void ReportFailure(GpuTexture texture)
    {
        var failure = Uploader.Failure;

        // No failure named: the console layout does not fit the desktop texture (Uploader.Subresources), which once left
        // textures unfilled without a word.
        if (failure is null)
        {
            if (Counters.Add(GpuResourceEvent.UploadRefused) <= LoggedFailures)
            {
                var console = texture.Console;
                _log.Warn($"[d3d12_xs] texture at 0x{texture.Address:x} ({console.Width}x{console.Height}x{console.DepthOrArraySize}, {console.MipLevels} mips, format {console.Format}, layout 0x{console.Layout:x}) not filled: its console layout does not fit the desktop texture");
            }

            return;
        }

        if (Counters.Add(GpuResourceEvent.UploadFailed) <= LoggedFailures)
        {
            _log.Warn($"[d3d12_xs] texture at 0x{texture.Address:x} ({texture.Size} bytes) not filled from memory: {failure}");
        }
    }

    /// <summary>
    /// Memory at console address <paramref name="address"/> changed behind the textures filled from it (a DirectStorage
    /// request, a page mapped under them): each is refreshed before the next submission (<see cref="RefreshWritten"/>).
    /// The game streams a texture's mips into memory after it made the texture and its views, so the fill those made
    /// found the memory empty or unmapped, and nothing refreshed it again (the material textures had no texels).
    /// </summary>
    public void MarkWritten(ulong address, ulong bytes)
    {
        MarkWritten(address, bytes, TextureRefreshCauses.Reported);
    }

    /// <summary>As <see cref="MarkWritten(ulong, ulong)"/>, for <paramref name="cause"/> (<see cref="TextureRefreshCauses"/>).</summary>
    public void MarkWritten(ulong address, ulong bytes, int cause)
    {
        if (AddressWatch.Touches(address, bytes))
        {
            NoteWritten(address, bytes);
        }

        Deferrals.Mapped(address, bytes);

        foreach (var texture in Registry.Overlapping(address, bytes))
        {
            // Memory under it is mapped or written now: it no longer stands for memory the game never mapped.
            Refund(texture);

            if (texture.GpuWritten || texture.CopiedInto)
            {
                continue;
            }

            ulong start = Math.Max(address, texture.Address) - texture.Address;
            ulong end = Math.Min(address + bytes, texture.Address + texture.Size) - texture.Address;
            texture.MarkPages(start, end);
            texture.MarkCause(cause);

            if (Memory.MemoryCensus.Active is not null)
            {
                texture.MarkReported(start, end);
            }

            Writes.Add(texture);
        }
    }

    /// <summary><c>--watch-address</c>: a write over the watched range, with what each texture there makes of it.</summary>
    private void NoteWritten(ulong address, ulong bytes)
    {
        var textures = Registry.Overlapping(address, bytes).Select(WatchedState);
        AddressWatch.Note($"memory written (DirectStorage or a page mapped); {string.Join(", ", textures)}", address, bytes);
    }

    /// <summary>A texture and whether a write refreshes it, for <see cref="NoteWritten"/>.</summary>
    private static string WatchedState(GpuTexture texture)
    {
        if (texture.GpuWritten)
        {
            return $"texture 0x{texture.Address:x} GPU-written: not refreshed";
        }

        if (texture.CopiedInto)
        {
            return $"texture 0x{texture.Address:x} copied into: not refreshed";
        }

        return $"texture 0x{texture.Address:x} refreshed";
    }

    /// <summary>
    /// Before a submission: the textures <see cref="MarkWritten(ulong, ulong)"/> named are current (the refresh worker did most of
    /// them meanwhile; this thread takes the rest and waits for the ones in progress).
    /// </summary>
    public void RefreshWritten(nint device)
    {
        // First the views that waited for memory mapped since: their textures are made here and filled with the rest.
        Deferrals.Write(device);
        Writes.Settle(device);
    }

    /// <summary>The written textures' refresh, off the submitting thread (<see cref="TextureRefreshWorker"/>).</summary>
    internal TextureRefreshWorker Writes { get; }

    /// <summary>
    /// Refills the whole of <paramref name="texture"/> from memory read through the kernel, as a first fill or when its
    /// page hashes are unknown (the refresh worker's fallback).
    /// </summary>
    internal void RefreshWhole(nint device, GpuTexture texture)
    {
        Refresh(device, texture, throughKernel: true);
    }

    /// <summary>This thread's copy buffer of at least <paramref name="size"/> bytes.</summary>
    internal static byte* CopyBuffer(ulong size)
    {
        return KernelCopy(size);
    }

    /// <summary>
    /// A GPU copy writes <paramref name="desktop"/>, the texture registered at <paramref name="address"/>: from now on
    /// its memory no longer refreshes it (victory-gta6 keeps a host-written texture the same way).
    /// </summary>
    [HotPath]
    public void MarkCopiedInto(ulong address, nint desktop)
    {
        var texture = Registry.Find(address);

        if (texture is not null && texture.Address == address && texture.Desktop == desktop)
        {
            texture.CopiedAgain();
        }
    }

    /// <summary>
    /// A page mapped to another frame under textures a GPU copy wrote (<see cref="MarkCopiedInto"/>): once every page of
    /// one has been since the copy, its memory is the texture again (the game moves streamed textures to other frames
    /// that already hold their texels), so it is filled whole from there. Such textures dropped every later mark and
    /// kept the zeros of their creation (the diner walls drew black).
    /// </summary>
    public void Remapped(ulong address, ulong bytes)
    {
        foreach (var texture in Registry.Overlapping(address, bytes))
        {
            ulong start = Math.Max(address, texture.Address) - texture.Address;
            ulong end = Math.Min(address + bytes, texture.Address + texture.Size) - texture.Address;

            if (texture.GpuWritten || !texture.RemappedWhole(start, end))
            {
                continue;
            }

            // Filled whole: the page hashes are of bytes the copy replaced on the desktop, so a page equal to them is not the texture's.
            lock (texture.RefreshGate)
            {
                texture.PageHashes = null;
                texture.UploadedHash = 0;
            }

            Counters.Add(GpuResourceEvent.RemappedAfterCopy);
            texture.MarkPages(0, texture.Size);
            texture.MarkCause(TextureRefreshCauses.Reported);
            Writes.Add(texture);
        }
    }

    /// <summary>
    /// The game mapped the texture at <paramref name="address"/> (resource Map): the CPU writes its bytes whenever it
    /// likes (video frames decoded into it, for one), so from now on it is checked once a frame.
    /// </summary>
    public void Watch(ulong address)
    {
        var texture = Registry.Find(address);

        if (texture is null || texture.GpuWritten || texture.Watched || texture.Address != address)
        {
            return;
        }

        lock (_watchGate)
        {
            if (texture.Watched)
            {
                return;
            }

            texture.Watched = true;
            Volatile.Write(ref _watched, [.. _watched, texture]);
        }

        _log.Detail($"  [d3d12_xs] texture at 0x{address:x} mapped by the CPU: checked for new bytes every frame ({_watched.Length} such)");
    }

    /// <summary><c>--texture-state-dump &lt;file&gt;@&lt;present&gt;</c>: the texture states at that present, once.</summary>
    public static (string Path, long Present)? StateDump { get; set; }

    private void DumpStates(long frame)
    {
        var dump = StateDump;

        if (dump is null || dump.Value.Present != frame)
        {
            return;
        }

        StateDump = null;
        Conversion.Dump(dump.Value.Path, frame);
    }

    /// <summary>
    /// Once per <paramref name="frame"/> (the present count): releases retired textures past their grace period and
    /// refreshes the watched textures still registered.
    /// </summary>
    public void RefreshWatched(nint device, long frame)
    {
        if (Volatile.Read(ref _checkedFrame) == frame || Interlocked.Exchange(ref _checkedFrame, frame) == frame)
        {
            return;
        }

        Volatile.Write(ref _device, device);
        AddressWatch.Sample(_source, _log, frame);
        Diagnostics.DecorationWatch.Sample(_log, frame);

        Registry.Advance(frame);
        Placed.Trim();
        DumpStates(frame);
        var textures = WatchedToRefresh();

        // Checked page by page against their page hashes, only the changed subresources uploaded, here on the submitting
        // thread in parallel: the game has finished writing this frame's bytes (a video plane, the glyph cache) by its
        // submission. On the refresh worker they were read while the decoder wrote the next frame, and a Bink video
        // showed a band of another frame across it.
        TextureRefreshCauses.Frame(frame);
        TextureUploadFrames.Frame(frame);
        TextureUploadProfile.Frame(frame);
        Writes.NextFrame();

        foreach (var texture in textures)
        {
            TextureRefreshStats.AddWatched();
            texture.MarkPages(0, texture.Size);
            texture.MarkCause(TextureRefreshCauses.Watched);

            // The CPU maps it: its writes are expected, not unreported (the memory census).
            if (Memory.MemoryCensus.Active is not null)
            {
                texture.MarkReported(0, texture.Size);
            }
        }

        // Streams (new bytes at every check: a video plane) are filled on the GPU from game memory; the rest are read here.
        List<GpuTexture> onCpu = [];
        TextureUploadProfile.As(TextureUploadProfile.Submission, () => onCpu = Detiles.Refresh(device, textures));
        Parallel.ForEach(onCpu, new ParallelOptions { MaxDegreeOfParallelism = TextureRefreshWorker.SettleThreads }, texture => TextureUploadProfile.As(TextureUploadProfile.Submission, () => CheckOnCpu(device, texture)));
    }

    /// <summary>A frame check on the CPU, its outcome noted for <see cref="Detiles"/>: whether it uploaded new bytes.</summary>
    private void CheckOnCpu(nint device, GpuTexture texture)
    {
        int before = Volatile.Read(ref texture.Uploads);
        Writes.RefreshNow(device, texture);
        GpuDetiles.Checked(texture, Volatile.Read(ref texture.Uploads) != before);
    }

    /// <summary>
    /// The CPU-mapped textures the frame check reads: every registered one, except, with <c>--texture-convert-once</c>,
    /// those guarded and unwritten and those outside XMem pages write watch saw unwritten.
    /// </summary>
    private List<GpuTexture> WatchedToRefresh()
    {
        var textures = new List<GpuTexture>();
        var outsideXMem = new List<GpuTexture>();
        int retired = 0;

        foreach (var texture in Volatile.Read(ref _watched))
        {
            if (Registry.Find(texture.Address) != texture)
            {
                retired++;
            }
            else if (texture.CopiedInto)
            {
                Counters.Add(GpuResourceEvent.UploadKeptCopy);
            }
            else if (texture.Converted && !texture.HasDirty)
            {
                // Converted once: guarded, and no CPU write since its last refresh, so its bytes are as uploaded.
                Counters.Add(GpuResourceEvent.WatchedGuarded);
            }
            else if (texture.Fill == TextureFillReason.NotXMem && !texture.HasDirty)
            {
                // Outside XMem pages: read only when write watch saw a page of it written since the last frame check.
                outsideXMem.Add(texture);
            }
            else if (!texture.GpuWritten && texture.Layout.PlaneCount == 1)
            {
                textures.Add(texture);
            }
        }

        if (retired != 0)
        {
            Forget();
        }

        var written = WatchedWrites.Written(outsideXMem);

        for (int i = written.Count; i < outsideXMem.Count; i++)
        {
            Counters.Add(GpuResourceEvent.WatchedUnwritten);
        }

        textures.AddRange(written);

        return textures;
    }

    /// <summary>Drops the watched textures no longer registered (retired): they were walked every frame for good.</summary>
    private void Forget()
    {
        lock (_watchGate)
        {
            Volatile.Write(ref _watched, [.. _watched.Where(texture => Registry.Find(texture.Address) == texture)]);
        }
    }

    public void Dispose()
    {
        Writes.Dispose();
        Registry.Dispose();
        Uploader.Dispose();
    }

    private GpuTexture Register(ulong address, ResourceDescription* description, nint desktop, int format, int state, bool gpuWritten)
    {
        XgLayoutBuilder.Build(ToXg(description), out var layout);
        var texture = new GpuTexture(address, *description, desktop, format, state, gpuWritten, layout) { Order = Interlocked.Increment(ref _registered) };
        ((delegate* unmanaged<nint, uint>)ComObject.Slot(desktop, AddRefSlot))(desktop);

        Conversion.Registered(texture);
        Registry.Register(texture);
        Deferrals.Registered(texture);
        AddressWatch.Made(address, texture.Size, description->Width, description->Height, description->Format);

        if (_log.DetailEnabled)
        {
            string writer = gpuWritten ? "GPU-written" : "filled from memory";
            _log.Detail($"  [d3d12_xs] texture at 0x{address:x}: {description->Width}x{description->Height}x{description->DepthOrArraySize}, {description->MipLevels} mips, format {format}, layout 0x{description->Layout:x}, 0x{layout.Size:x} bytes, {writer}");
        }

        return texture;
    }

    /// <summary>
    /// The bytes at <paramref name="source"/> read through the kernel (ReadProcessMemory) into this thread's copy buffer,
    /// valid until the thread's next call; null when a page went away. The buffer is native and kept: a managed array of
    /// a watched texture's size (a 3840x2160 video plane, the 2048x2048 glyph cache) went to the large object heap every
    /// frame, and each such allocation counts toward a full collection.
    /// </summary>
    private static byte* ReadThroughKernel(byte* source, ulong size)
    {
        byte* copy = KernelCopy(size);
        nuint done = 0;

        if (Kernel32.ReadProcessMemory(Kernel32.GetCurrentProcess(), (nint)source, copy, (nuint)size, &done) == 0 || done != (nuint)size)
        {
            return null;
        }

        return copy;
    }

    /// <summary>This thread's copy buffer, grown to <paramref name="size"/> bytes.</summary>
    private static byte* KernelCopy(ulong size)
    {
        if ((nuint)size > _kernelCopyBytes)
        {
            _kernelCopy = (byte*)NativeMemory.Realloc(_kernelCopy, (nuint)size);
            _kernelCopyBytes = (nuint)size;
        }

        return _kernelCopy;
    }

    /// <summary>
    /// A read-only single-sample texture placed in a shared heap (<see cref="PlacedTextureHeaps"/>),
    /// else (or when placing fails) a committed one.
    /// </summary>
    private int CreateTexture(nint device, ResourceDescription* description, int state, void* clear, bool readOnly, out nint resource)
    {
        if (PlacedTextureHeaps.Enabled && readOnly && description->SampleCount <= 1)
        {
            int hr = Placed.Create(device, description, state, clear, out resource);

            if (!HResult.Failed(hr))
            {
                return hr;
            }

            Counters.Add(GpuResourceEvent.PlacedFailed);
        }

        return CreateCommitted(device, description, state, clear, out resource);
    }

    private static int CreateCommitted(nint device, ResourceDescription* description, int state, void* clear, out nint resource)
    {
        int* properties = stackalloc int[] { DefaultHeapType, 0, 0, 0, 0 };
        Guid iid = ResourceIid;
        nint created = 0;
        var create = (delegate* unmanaged<nint, int*, int, ResourceDescription*, int, void*, Guid*, nint*, int>)ComObject.Slot(device, DesktopCreateCommittedResourceSlot);
        int hr = create(device, properties, NoHeapFlags, description, state, clear, &iid, &created);
        resource = created;

        return hr;
    }

    /// <summary>The XG desc of a console resource desc: the same D3D12_RESOURCE_DESC fields.</summary>
    internal static XgResourceDesc ToXg(ResourceDescription* description)
    {
        return new XgResourceDesc
        {
            Dimension = (uint)description->Dimension,
            Alignment = description->Alignment,
            Width = description->Width,
            Height = description->Height,
            DepthOrArraySize = description->DepthOrArraySize,
            MipLevels = description->MipLevels,
            Format = (uint)description->Format,
            SampleCount = description->SampleCount,
            SampleQuality = description->SampleQuality,
            Layout = (uint)description->Layout,
            Flags = (uint)description->Flags,
        };
    }
}
