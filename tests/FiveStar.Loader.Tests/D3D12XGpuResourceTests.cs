// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Resources;
using FiveStar.Loader.Shims.Xg;
using FiveStar.Loader.Tests.Support;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>Textures and samplers at console GPU addresses: device slots 133, 70 and 61.</summary>
public sealed unsafe class D3D12XGpuResourceTests
{
    private const int Size = 64;
    private const int DefaultHeap = 1;
    private const ulong TextureBytes = 0x1000;
    private const int Mips = 2;
    private const int Rgba8Unorm = 28;
    private const int Texture2D = 3;
    private const int SrvTexture2D = 4;
    private const int DefaultComponentMapping = 0x1688;

    /// <summary>D3D12_TEX2D_SRV::MipLevels: the union starts at +0x10 (8-byte aligned), MostDetailedMip first.</summary>
    private const int TextureMipLevelsWord = 5;
    private const int ShaderResourceLayout = 6;
    private const int ShaderResourceState = 0xC0;
    private const ulong RangeBytes = 0x20000;
    private const uint Reserve64K = 0x20402000;
    private const uint CpuReadWrite = 0x4;
    private const uint GpuOnly = 0x801;
    private const int MapSlot = 8;
    private const int CloseSlot = 9;
    private const int CopyTextureRegionXSlot = 85;
    private const int UploadHeap = 2;
    private const int GenericRead = 0xAC3;

    [Fact]
    public void A_texture_whose_memory_went_to_another_is_released_after_its_grace_period()
    {
        using var test = TestRuntime.Create();
        var device = new XboxDevice(test);
        var registry = GpuTextureRegistry.OfQueues();

        // Streamed: B takes part of A's memory. Aliased: C is another texture over exactly B's range.
        registry.Register(Texture(test, device, 0x10000));
        registry.Register(Texture(test, device, 0x10800));
        registry.Register(Texture(test, device, 0x10800));

        var released = new List<GpuTexture>();
        registry.Releasing = released.Add;
        registry.Advance(GpuTextureRegistry.GraceFrames - 1);
        Assert.Equal(0, registry.Released);
        registry.Advance(GpuTextureRegistry.GraceFrames);

        Assert.Equal(1, registry.Released);
        Assert.Equal(1, registry.RetiredCount);
        Assert.Equal(0x10000UL, Assert.Single(released).Address);
        Assert.Contains("aliased 1, 0.00 GB", registry.Summary, StringComparison.Ordinal);
        registry.Dispose();
    }

    /// <summary>Kept aliases stay within their bytes: past them the oldest kept, of any range, is released after its grace.</summary>
    [Fact]
    public void Kept_aliases_past_their_bytes_release_the_oldest()
    {
        using var test = TestRuntime.Create();
        var device = new XboxDevice(test);
        var registry = new GpuTextureRegistry(() => [], () => []);
        long cap = GpuTextureRegistry.KeptAliasBytes;

        try
        {
            GpuTextureRegistry.KeptAliasBytes = (long)TextureBytes * 2;

            // Three ranges each reused once: three kept, one past the cap.
            foreach (ulong address in new ulong[] { 0x10000, 0x20000, 0x30000 })
            {
                registry.Register(Texture(test, device, address));
                registry.Register(Texture(test, device, address));
            }

            // At the present: the oldest kept is still named by a view record and stays; the next oldest is aged (held
            // until its grace ends), the newest kept.
            var released = new List<GpuTexture>();
            registry.Referenced = texture => texture.Address == 0x10000;
            registry.Releasing = released.Add;
            registry.Advance(1);

            Assert.Equal(3 * (long)TextureBytes, registry.KeptBytes);
            registry.Advance(1 + GpuTextureRegistry.AliasGraceFrames);

            Assert.Equal(0x20000UL, Assert.Single(released).Address);
            Assert.Equal(2 * (long)TextureBytes, registry.KeptBytes);
            Assert.Equal(2, registry.RetiredCount);
            registry.Dispose();
        }
        finally
        {
            GpuTextureRegistry.KeptAliasBytes = cap;
        }
    }

    [Fact]
    public void A_retired_texture_waits_for_the_work_the_queues_had_submitted_when_it_was_retired()
    {
        using var test = TestRuntime.Create();
        var device = new XboxDevice(test);
        ulong[] submitted = [5, 9];
        ulong[] completed = [5, 8];
        var registry = new GpuTextureRegistry(() => submitted, () => completed);

        registry.Register(Texture(test, device, 0x10000));
        registry.Register(Texture(test, device, 0x10800));

        // Past the grace, but queue 2 has not finished value 9: kept; then it has.
        registry.Advance(GpuTextureRegistry.GraceFrames);
        Assert.Equal(0, registry.Released);
        completed = [5, 9];
        registry.Advance(GpuTextureRegistry.GraceFrames + 1);
        Assert.Equal(1, registry.Released);

        Assert.True(GpuTextureRegistry.Finished([], []));
        Assert.False(GpuTextureRegistry.Finished([1, 2], [1]));
        registry.Dispose();
    }

    [Fact]
    public void Textures_retired_together_are_released_together_behind_a_gpu_that_runs_late()
    {
        using var test = TestRuntime.Create();
        var device = new XboxDevice(test);
        long frame = 0;

        // The queue submits one value a present and the GPU finishes it three presents later.
        var registry = new GpuTextureRegistry(() => [(ulong)frame + 100], () => [(ulong)Math.Max(0, frame + 97)]);

        for (int i = 0; i < 40; i++)
        {
            registry.Register(Texture(test, device, 0x100000 + ((ulong)i * 0x10000)));
            registry.Register(Texture(test, device, 0x100800 + ((ulong)i * 0x10000)));
        }

        // One boot released one texture per GPU latency, the head taking the submitted values only at the front.
        for (frame = 1; frame <= GpuTextureRegistry.GraceFrames + 4; frame++)
        {
            registry.Advance(frame);
        }

        Assert.Equal(40, registry.Released);
        registry.Dispose();
    }

    /// <summary>A texture over memory the game unmapped is counted, and no longer once the memory is mapped again.</summary>
    [Fact]
    public void A_texture_over_memory_the_game_unmapped_is_counted_until_it_is_mapped_again()
    {
        using var test = TestRuntime.Create();
        var device = new XboxDevice(test);
        var registry = new GpuTextureRegistry(() => [], () => []);
        registry.Register(Texture(test, device, 0x100000));
        registry.Register(Texture(test, device, 0x200000));

        Assert.Equal(0, registry.Unmapped(0x300000, 0x10000));
        Assert.Equal(1, registry.Unmapped(0x100000, 0x10000));
        Assert.Contains("1 live over unmapped memory", registry.Summary, StringComparison.Ordinal);

        registry.Mapped(0x100000, 0x10000);
        Assert.Contains("0 live over unmapped memory", registry.Summary, StringComparison.Ordinal);
        Assert.NotNull(registry.Find(0x100000));
        registry.Dispose();
    }

    /// <summary>
    /// Unmaps, remaps and frame advances on the game's threads run beside the summary the sampler and the hang watch read:
    /// none waits on another for good.
    /// </summary>
    [Fact]
    public void Unmaps_and_releases_run_beside_the_summary_without_blocking_it()
    {
        const long FramesPerRound = 600;
        using var test = TestRuntime.Create();
        var device = new XboxDevice(test);
        var registry = new GpuTextureRegistry(() => [], () => []);
        var textures = Enumerable.Range(0, 64).Select(i => Texture(test, device, 0x100000 + ((ulong)i * 0x10000))).ToArray();

        bool done = false;
        var game = new Thread(() =>
        {
            for (int round = 0; round < 200; round++)
            {
                var texture = textures[round % textures.Length];
                registry.Register(texture);
                registry.Unmapped(texture.Address, 0x10000);
                registry.Mapped(texture.Address, 0x10000);
                registry.Unmapped(texture.Address, 0x10000);
                registry.Advance(round * FramesPerRound);
            }

            Volatile.Write(ref done, true);
        });
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                Assert.Contains("textures", registry.Summary, StringComparison.Ordinal);
            }
        });

        game.Start();
        sampler.Start();

        Assert.True(game.Join(TimeSpan.FromSeconds(30)) && sampler.Join(TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData(GpuTextureRegistry.DefaultKeptAliases)]
    [InlineData(2)]
    public void Older_textures_over_one_range_are_released_after_the_longer_grace_and_the_newest_kept(int kept)
    {
        using var test = TestRuntime.Create();
        var device = new XboxDevice(test);
        var registry = GpuTextureRegistry.OfQueues(kept);

        // A streaming slot reused four times: three retired over exactly its range, the older ones past those kept.
        for (int i = 0; i < 4; i++)
        {
            registry.Register(Texture(test, device, 0x10000));
        }

        registry.Advance(GpuTextureRegistry.AliasGraceFrames - 1);
        Assert.Equal(0, registry.Released);
        registry.Advance(GpuTextureRegistry.AliasGraceFrames);

        Assert.Equal(3 - kept, registry.Released);
        Assert.Equal(kept, registry.RetiredCount);
        registry.Dispose();
    }

    [Fact]
    public void A_placed_texture_gives_its_heap_range_back_when_it_is_destroyed()
    {
        using var test = TestRuntime.Create();
        _ = new XboxDevice(test);
        nint device = test.Runtime.D3D12X.Objects.DesktopDevice;
        var heaps = new PlacedTextureHeaps();
        var description = new ResourceDescription { Dimension = Texture2D, Width = Size, Height = Size, DepthOrArraySize = 1, MipLevels = 1, Format = Rgba8Unorm, SampleCount = 1 };

        Assert.Equal(0, heaps.Create(device, &description, ShaderResourceState, null, out nint first));
        Assert.StartsWith("placed textures: 1 live in 1 heaps", heaps.Summary, StringComparison.Ordinal);

        // The runtime releases the range's owner with the texture; the next texture takes the range again.
        FiveStar.Loader.Native.ComObject.Release(first);
        Assert.StartsWith("placed textures: 0 live in 1 heaps", heaps.Summary, StringComparison.Ordinal);
        Assert.Equal(0, heaps.Create(device, &description, ShaderResourceState, null, out nint second));
        Assert.StartsWith("placed textures: 1 live in 1 heaps", heaps.Summary, StringComparison.Ordinal);
        FiveStar.Loader.Native.ComObject.Release(second);
    }

    [Fact]
    public void Placing_and_releasing_textures_round_after_round_reuses_the_heaps()
    {
        using var test = TestRuntime.Create();
        _ = new XboxDevice(test);
        nint device = test.Runtime.D3D12X.Objects.DesktopDevice;
        var heaps = new PlacedTextureHeaps();

        var random = new Random(5);
        var live = new List<nint>();
        long firstBytes = 0;

        // 4 MB textures, 40 live at most: 160 MB, three 64 MB heaps. Half go and come back each round.
        var description = new ResourceDescription { Dimension = Texture2D, Width = 1024, Height = 1024, DepthOrArraySize = 1, MipLevels = 1, Format = Rgba8Unorm, SampleCount = 1 };

        for (int round = 0; round < 20; round++)
        {
            while (live.Count < 40)
            {
                Assert.Equal(0, heaps.Create(device, &description, ShaderResourceState, null, out nint texture));
                live.Add(texture);
            }

            if (round == 0)
            {
                firstBytes = heaps.Bytes;
            }

            Assert.Equal(firstBytes, heaps.Bytes);
            Assert.Equal(40L << 22, heaps.UsedBytes);

            foreach (var texture in live.OrderBy(_ => random.Next()).Take(20).ToList())
            {
                FiveStar.Loader.Native.ComObject.Release(texture);
                live.Remove(texture);
            }

            Assert.Equal(20L << 22, heaps.UsedBytes);
        }

        live.ForEach(texture => FiveStar.Loader.Native.ComObject.Release(texture));
        Assert.Equal(0, heaps.UsedBytes);
    }

    [Fact]
    public void A_shared_heap_that_stays_empty_goes_back_but_one_empty_heap_stays()
    {
        using var test = TestRuntime.Create();
        _ = new XboxDevice(test);
        nint device = test.Runtime.D3D12X.Objects.DesktopDevice;
        var heaps = new PlacedTextureHeaps { EmptyMilliseconds = 0 };

        // Five 16 MB textures: four fill the first 64 MB heap, the fifth starts a second.
        var description = new ResourceDescription { Dimension = Texture2D, Width = 2048, Height = 2048, DepthOrArraySize = 1, MipLevels = 1, Format = Rgba8Unorm, SampleCount = 1 };
        var textures = new List<nint>();

        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(0, heaps.Create(device, &description, ShaderResourceState, null, out nint texture));
            textures.Add(texture);
        }

        Assert.Contains("live in 2 heaps (0.1 GB, 0.1 GB used)", heaps.Summary, StringComparison.Ordinal);
        textures.ForEach(texture => FiveStar.Loader.Native.ComObject.Release(texture));
        Assert.Contains("0 live in 1 heaps (0.1 GB, 0.0 GB used), 1 empty heaps returned", heaps.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_tiled_texture_written_by_the_cpu_reads_back_linear_through_a_slot_70_view()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();

        // Slot 133 first (as the game does), while the memory is still empty; the CPU then writes the console tiling.
        nint placed = PlaceTexture(device, gpu, description);
        byte[][] linear = [Pattern(Size, 0), Pattern(Size / 2, 1)];
        Tile(description, cpu, linear);

        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);

        // The view queues the check of the texture's pages; the next submission has it done.
        RunEmptyList(test, device);

        for (uint mip = 0; mip < Mips; mip++)
        {
            uint extent = (uint)Size >> (int)mip;
            uint[] texels = probe.Read(extent, extent, mip, test.Runtime.D3D12X.Textures.Uploader.OrderBefore);
            Assert.Equal(linear[mip], texels.SelectMany(BitConverter.GetBytes).ToArray());
        }

        var counters = test.Runtime.D3D12X.Textures.Counters;
        Assert.NotEqual(0, placed);
        Assert.Equal(1, counters[GpuResourceEvent.ViewResolved]);

        // The empty memory at creation, then the tiled bytes the view's check found changed.
        Assert.Equal(2, counters[GpuResourceEvent.Upload] + counters[GpuResourceEvent.UploadPartial]);
    }

    /// <summary>
    /// Mapped textures checked at a frame are read and hashed on several threads (GpuTextures.RefreshWatched) and uploaded in turn: each
    /// gets its own new bytes, and one whose bytes did not change is skipped.
    /// </summary>
    [Fact]
    public void Mapped_textures_refreshed_together_each_get_their_own_bytes()
    {
        const int Second = 0x8000;
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();

        nint device12 = test.Runtime.D3D12X.Objects.DesktopDevice;
        var textures = test.Runtime.D3D12X.Textures;
        nint[] placed = [PlaceTexture(device, gpu, description), PlaceTexture(device, gpu + Second, description)];

        foreach (nint texture in placed)
        {
            void* mapped = null;
            Assert.Equal(0, ((delegate* unmanaged<nint, uint, void*, void**, int>)XboxDevice.Vtable(texture)[MapSlot])(texture, 0, null, &mapped));
        }

        byte[][] first = [Pattern(Size, 9), Pattern(Size / 2, 10)];
        byte[][] second = [Pattern(Size, 11), Pattern(Size / 2, 12)];

        Tile(description, cpu, first);
        Tile(description, cpu + Second, second);
        textures.RefreshWatched(device12, 1);
        textures.Writes.Flush(device12);

        long uploads = textures.Counters[GpuResourceEvent.Upload];
        textures.RefreshWatched(device12, 2);
        textures.Writes.Flush(device12);

        using var firstProbe = new TextureProbe(device12);
        using var secondProbe = new TextureProbe(device12);

        CreateView(device, gpu, description, (nint)firstProbe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        CreateView(device, gpu + Second, description, (nint)secondProbe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        Assert.Equal(first[0], firstProbe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.Equal(second[0], secondProbe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.Equal(uploads, textures.Counters[GpuResourceEvent.Upload]);
    }

    /// <summary>
    /// Fills from several threads detile at once (outside the uploader's lock) and come round the 16 slots more than
    /// twice: every fill is made, and each texture ends with its own bytes.
    /// </summary>
    [Fact]
    public void Fills_from_several_threads_detile_at_once_and_each_texture_gets_its_bytes()
    {
        const int Second = 0x8000;
        const int Fills = 40;
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();

        nint device12 = test.Runtime.D3D12X.Objects.DesktopDevice;
        var textures = test.Runtime.D3D12X.Textures;
        PlaceTexture(device, gpu, description);
        PlaceTexture(device, gpu + Second, description);
        byte[][] first = [Pattern(Size, 13), Pattern(Size / 2, 14)];
        byte[][] second = [Pattern(Size, 15), Pattern(Size / 2, 16)];

        Tile(description, cpu, first);
        Tile(description, cpu + Second, second);
        var targets = new[] { (textures.Registry.Find((ulong)gpu)!, cpu), (textures.Registry.Find((ulong)(gpu + Second))!, cpu + Second) };
        int made = 0;

        Parallel.For(0, Fills, new ParallelOptions { MaxDegreeOfParallelism = 8 }, fill =>
        {
            var (texture, memory) = targets[fill % targets.Length];

            if (textures.Uploader.Upload(device12, texture, (byte*)memory))
            {
                Interlocked.Increment(ref made);
            }
        });

        using var firstProbe = new TextureProbe(device12);
        using var secondProbe = new TextureProbe(device12);

        CreateView(device, gpu, description, (nint)firstProbe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        CreateView(device, gpu + Second, description, (nint)secondProbe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        Assert.Equal(Fills, made);
        Assert.Equal(first[0], firstProbe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.Equal(second[0], secondProbe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
    }

    [Fact]
    public void A_mapped_texture_a_gpu_copy_wrote_keeps_the_copy_when_its_memory_changes()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();
        nint device12 = test.Runtime.D3D12X.Objects.DesktopDevice;
        var textures = test.Runtime.D3D12X.Textures;

        // The game maps the texture (checked every frame) and writes it; the frame check uploads that.
        nint placed = PlaceTexture(device, gpu, description);
        void* mapped = null;
        Assert.Equal(0, ((delegate* unmanaged<nint, uint, void*, void**, int>)XboxDevice.Vtable(placed)[MapSlot])(placed, 0, null, &mapped));
        Tile(description, cpu, [Pattern(Size, 4), Pattern(Size / 2, 5)]);
        textures.RefreshWatched(device12, 1);
        textures.Writes.Flush(device12);

        // A glyph-cache style update: list slot 85 copies new texels from an upload buffer into mip 0.
        byte[] copied = Pattern(Size, 6);
        nint upload = device.Buffer(UploadHeap, (ulong)copied.Length, GenericRead);
        void* staging = null;
        Assert.Equal(0, ((delegate* unmanaged<nint, uint, void*, void**, int>)XboxDevice.Vtable(upload)[MapSlot])(upload, 0, null, &staging));
        copied.CopyTo(new Span<byte>(staging, copied.Length));

        nint list = device.DirectList();
        var to = new CopyLocation { Resource = placed };
        var from = new CopyLocation { Resource = upload, Type = 1, Format = Rgba8Unorm, Width = Size, Height = Size, Depth = 1, RowPitch = Size * sizeof(uint) };
        ((delegate* unmanaged<nint, CopyLocation*, uint, uint, uint, CopyLocation*, void*, uint, void>)XboxDevice.Vtable(list)[CopyTextureRegionXSlot])(list, &to, 0, 0, 0, &from, null, 0);
        Assert.Equal(0, ((delegate* unmanaged<nint, int>)XboxDevice.Vtable(list)[CloseSlot])(list));
        device.Run(list);

        // The memory changes again (on the console it would now hold the copy): the frame check must not undo the copy.
        Tile(description, cpu, [Pattern(Size, 7), Pattern(Size / 2, 8)]);
        textures.RefreshWatched(device12, 2);
        textures.Writes.Flush(device12);

        using var probe = new TextureProbe(device12);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        Assert.Equal(copied, probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.True(textures.Counters[GpuResourceEvent.UploadKeptCopy] >= 1);
    }

    /// <summary>
    /// The game moves a streamed texture to other frames that already hold its texels: once every page under a texture
    /// a GPU copy wrote is mapped anew, its memory is the texture again. Such textures kept their creation's zeros.
    /// </summary>
    [Fact]
    public void A_texture_a_gpu_copy_wrote_is_filled_again_once_its_pages_are_mapped_to_other_frames()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu, _) = Reserved(test, mapped: true);
        var device = new XboxDevice(test);
        var description = Description();
        nint device12 = test.Runtime.D3D12X.Objects.DesktopDevice;
        var textures = test.Runtime.D3D12X.Textures;

        nint placed = PlaceTexture(device, gpu, description);
        using var probe = new TextureProbe(device12);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);

        // List slot 85 copies texels from an upload buffer into mip 0: the texture no longer follows its memory.
        byte[] copied = Pattern(Size, 6);
        nint upload = device.Buffer(UploadHeap, (ulong)copied.Length, GenericRead);
        void* staging = null;
        Assert.Equal(0, ((delegate* unmanaged<nint, uint, void*, void**, int>)XboxDevice.Vtable(upload)[MapSlot])(upload, 0, null, &staging));
        copied.CopyTo(new Span<byte>(staging, copied.Length));

        nint list = device.DirectList();
        var to = new CopyLocation { Resource = placed };
        var from = new CopyLocation { Resource = upload, Type = 1, Format = Rgba8Unorm, Width = Size, Height = Size, Depth = 1, RowPitch = Size * sizeof(uint) };
        ((delegate* unmanaged<nint, CopyLocation*, uint, uint, uint, CopyLocation*, void*, uint, void>)XboxDevice.Vtable(list)[CopyTextureRegionXSlot])(list, &to, 0, 0, 0, &from, null, 0);
        Assert.Equal(0, ((delegate* unmanaged<nint, int>)XboxDevice.Vtable(list)[CloseSlot])(list));
        device.Run(list);

        Assert.Equal(copied, probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());

        // Two other frames get the moved texels first, then are mapped where the texture's were.
        var allocate = (delegate* unmanaged<ulong, ulong*, ulong*, int>)test.Shim("xmem.dll", "XMemAllocatePhysicalPages");
        var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");
        var moved = new ulong[2];
        ulong count = 2;

        fixed (ulong* pages = moved)
        {
            Assert.Equal(1, allocate(0, &count, pages));
        }

        byte[][] linear = [Pattern(Size, 21), Pattern(Size / 2, 22)];
        WriteFrames(test, description, moved, linear);

        fixed (ulong* pages = moved)
        {
            Assert.Equal(cpu, map(cpu, 2, pages));
        }

        RunEmptyList(test, device);
        Assert.Equal(linear[0], probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.Equal(1, textures.Counters[GpuResourceEvent.RemappedAfterCopy]);
    }

    [Fact]
    public void A_texture_whose_upload_buffer_the_desktop_refuses_is_left_unfilled_and_filled_later()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();
        var uploader = test.Runtime.D3D12X.Textures.Uploader;
        var refuse = new SharpGen.Runtime.SharpGenException(SharpGen.Runtime.Result.OutOfMemory);

        // The memory holds data: all zero, it would be filled from the zero buffer, which needs no upload buffer.
        var normal = uploader.CreateStaging;
        Tile(description, cpu, [Pattern(Size, 7), Pattern(Size / 2, 8)]);

        // An upload buffer is system memory, which the heaps over the game's sections share; on a 16 GB machine they
        // took it all, the fill threw on the game's thread and the process ended (0xE0434352). Slot 133 succeeds.
        uploader.CreateStaging = (_, _) => throw refuse;
        nint placed = PlaceTexture(device, gpu, description);
        var counters = test.Runtime.D3D12X.Textures.Counters;
        Assert.NotEqual(0, placed);
        Assert.Equal(1, counters[GpuResourceEvent.UploadFailed]);
        Assert.Equal(0, counters[GpuResourceEvent.Upload]);

        // Once the desktop gives the buffer again, the view's refresh fills the texture.
        uploader.CreateStaging = normal;
        byte[][] linear = [Pattern(Size, 2), Pattern(Size / 2, 3)];
        Tile(description, cpu, linear);
        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        RunEmptyList(test, device);

        Assert.Equal(linear[0], probe.Read(Size, Size, 0, uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.Equal(1, counters[GpuResourceEvent.Upload]);
    }

    /// <summary>
    /// Memory that turned all zero reaches the texture from the zero buffer in video memory, no upload buffer used, and
    /// the zero fill's slot keeps the texture alive under its copy as any other slot does.
    /// </summary>
    [Fact]
    public void Zeroed_memory_is_copied_from_the_zero_buffer()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();
        Tile(description, cpu, [Pattern(Size, 5), Pattern(Size / 2, 6)]);
        PlaceTexture(device, gpu, description);

        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        var textures = test.Runtime.D3D12X.Textures;
        var texture = textures.Registry.Find((ulong)gpu)!;
        textures.Uploader.CreateStaging = (_, _) => throw new SharpGen.Runtime.SharpGenException(SharpGen.Runtime.Result.OutOfMemory);
        int references = References(texture.Desktop);

        Tile(description, cpu, [new byte[Pattern(Size, 0).Length], new byte[Pattern(Size / 2, 0).Length]]);
        textures.Refresh(test.Runtime.D3D12X.Objects.DesktopDevice, texture);

        Assert.All(probe.Read(Size, Size, 0, textures.Uploader.OrderBefore), texel => Assert.Equal(0u, texel));
        Assert.Equal(references + 1, References(texture.Desktop));
    }

    [Fact]
    public void A_submission_after_uploads_still_in_flight_reads_the_last_bytes()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();

        // Made over data, so its first fill takes one of the game thread's slots (all zero, it would take a zero slot).
        Tile(description, cpu, [Pattern(Size, 100), Pattern(Size / 2, 101)]);
        PlaceTexture(device, gpu, description);

        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        var textures = test.Runtime.D3D12X.Textures;
        var texture = textures.Registry.Find((ulong)gpu)!;

        // The references besides the slots' (a slot holds one until a fill finds its copy finished).
        byte[][] linear = [];
        var uploader = textures.Uploader;
        int references = References(texture.Desktop) - uploader.HeldTextures;

        // Many uploads, none waited for: a fill takes a slot whose copy has finished, or a new one.
        for (int round = 0; round < 40; round++)
        {
            linear = [Pattern(Size, round), Pattern(Size / 2, round + 1)];
            Tile(description, cpu, linear);
            textures.Refresh(test.Runtime.D3D12X.Objects.DesktopDevice, texture);
        }

        uint[] texels = probe.Read(Size, Size, 0, uploader.OrderBefore);
        Assert.Equal(linear[0], texels.SelectMany(BitConverter.GetBytes).ToArray());

        // A slot holds the texture its last copy wrote until a fill finds that copy finished: a texture retired and
        // released right after a fill stays alive under the copy. The last fill's slot holds it still.
        Assert.True(uploader.HeldTextures >= 1);
        Assert.Equal(references + uploader.HeldTextures, References(texture.Desktop));
    }

    /// <summary>
    /// The game threads' slots stop growing at the cap of their upload buffers: past it a fill takes a slot there is,
    /// waiting for its copy if it must, and the bytes still arrive in order.
    /// </summary>
    [Fact]
    public void Game_thread_fills_make_no_slot_past_the_cap_of_their_upload_buffers()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;
        textures.Uploader.GamePoolByteCap = 0;

        Tile(description, cpu, [Pattern(Size, 100), Pattern(Size / 2, 101)]);
        PlaceTexture(device, gpu, description);
        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        var texture = textures.Registry.Find((ulong)gpu)!;
        byte[][] linear = [];

        for (int round = 0; round < 40; round++)
        {
            linear = [Pattern(Size, round), Pattern(Size / 2, round + 1)];
            Tile(description, cpu, linear);
            textures.Refresh(test.Runtime.D3D12X.Objects.DesktopDevice, texture);
        }

        Assert.InRange(textures.Uploader.GamePoolSlots, 1, GpuTextureUploader.GameSlots);
        Assert.Equal(linear[0], probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
    }

    /// <summary>
    /// A new slot the desktop refuses its upload buffer does not fail a game thread's fill while there is another slot:
    /// the fill takes that one, and the pool makes no more.
    /// </summary>
    [Fact]
    public void A_fill_whose_new_slot_gets_no_upload_buffer_takes_a_slot_there_is()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu) = AliasedPages(test);
        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;

        Tile(description, cpu, [Pattern(Size, 100), Pattern(Size / 2, 101)]);
        PlaceTexture(device, gpu, description);
        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        var texture = textures.Registry.Find((ulong)gpu)!;
        textures.Uploader.CreateStaging = (_, _) => throw new SharpGen.Runtime.SharpGenException(SharpGen.Runtime.Result.OutOfMemory);

        byte[][] linear = [Pattern(Size, 9), Pattern(Size / 2, 10)];
        Tile(description, cpu, linear);
        textures.Refresh(test.Runtime.D3D12X.Objects.DesktopDevice, texture);

        Assert.Equal(0, textures.Counters[GpuResourceEvent.UploadFailed]);
        Assert.Equal(1, textures.Uploader.GamePoolSlots);
        Assert.Equal(linear[0], probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
    }

    /// <summary>
    /// The game's streaming: the texture and its view are made first, then DirectStorage writes the mips into the
    /// texture's physical pages. one boot's material textures stayed empty: nothing refreshed them after the view's fill.
    /// </summary>
    [Fact]
    public void A_texture_directstorage_writes_after_its_view_is_refreshed_before_the_next_submission()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu, frames) = Reserved(test, mapped: true);
        var device = new XboxDevice(test);
        var description = Description();
        nint device12 = test.Runtime.D3D12X.Objects.DesktopDevice;
        var textures = test.Runtime.D3D12X.Textures;

        PlaceTexture(device, gpu, description);
        using var probe = new TextureProbe(device12);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        long filled = textures.Counters[GpuResourceEvent.Upload];

        // A page-list request (PhysicalPageSink) writes the tiled bytes into the frames; the CPU never touches them.
        byte[][] linear = [Pattern(Size, 9), Pattern(Size / 2, 10)];
        WriteFrames(test, description, frames, linear);
        Assert.True(textures.Counters[GpuResourceEvent.Written] >= 1);
        Assert.Equal(filled, textures.Counters[GpuResourceEvent.Upload]);

        // The next submission refreshes it (the pages it changed), once.
        RunEmptyList(test, device);
        Assert.Equal(linear[0], probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.Equal(filled + 1, textures.Counters[GpuResourceEvent.Upload] + textures.Counters[GpuResourceEvent.UploadPartial]);
        RunEmptyList(test, device);
        Assert.Equal(filled + 1, textures.Counters[GpuResourceEvent.Upload] + textures.Counters[GpuResourceEvent.UploadPartial]);
        Assert.True(cpu != 0);
    }

    /// <summary>A texture made over pages not mapped yet is unreadable then, and filled once the game maps its pages.</summary>
    [Fact]
    public void A_texture_made_before_its_pages_are_mapped_is_filled_once_they_are()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu, frames) = Reserved(test, mapped: false);
        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;

        // The mips are read into the pages before they are mapped anywhere: no texture can know of that write.
        byte[][] linear = [Pattern(Size, 11), Pattern(Size / 2, 12)];
        WriteFrames(test, description, frames, linear);
        PlaceTexture(device, gpu, description);

        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        Assert.True(textures.Counters[GpuResourceEvent.UploadUnreadable] >= 1);
        Assert.Equal(1, textures.Counters[GpuResourceEvent.ViewCheckQueued]);
        Assert.Equal(0, textures.Counters[GpuResourceEvent.Upload]);

        // The view stays the game's; mapping the pages and the next submission fill the texture behind it.
        var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");

        fixed (ulong* pages = frames)
        {
            Assert.Equal(cpu, map(cpu, (ulong)frames.Length, pages));
        }

        RunEmptyList(test, device);
        Assert.Equal(linear[0], probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.True(textures.Counters[GpuResourceEvent.WrittenRefreshed] >= 1);
    }

    /// <summary>
    /// Pages the game maps at the GPU-only alias itself, not at the CPU range: the CPU range stays unmapped, so the
    /// whole-range read refused the texture; it is read from the alias's pages (UploadUnreadable on every refresh).
    /// </summary>
    [Fact]
    public void A_texture_whose_pages_are_mapped_only_at_its_gpu_alias_is_filled_from_them()
    {
        using var test = TestRuntime.Create();
        var (_, gpu, frames) = Reserved(test, mapped: false);
        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;

        byte[][] linear = [Pattern(Size, 13), Pattern(Size / 2, 14)];
        WriteFrames(test, description, frames, linear);
        var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");

        fixed (ulong* pages = frames)
        {
            Assert.Equal(gpu, map(gpu, (ulong)frames.Length, pages));
        }

        PlaceTexture(device, gpu, description);
        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);

        Assert.Equal(linear[0], probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        Assert.True(textures.Counters[GpuResourceEvent.UploadGathered] >= 1);
    }

    /// <summary>
    /// A placed texture nothing could fill yet reads zeros: its heap range may hold an older texture's bytes, which D3D12
    /// does not clear (one boot's green and red stripes behind the credits).
    /// </summary>
    [Fact]
    public void A_placed_texture_its_memory_cannot_fill_yet_reads_zeros()
    {
        using var test = TestRuntime.Create();
        var (_, gpu, _) = Reserved(test, mapped: false);
        var (mappedCpu, mappedGpu, _) = Reserved(test, mapped: true);

        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;
        bool placed = PlacedTextureHeaps.Enabled;

        try
        {
            PlacedTextureHeaps.Enabled = true;

            // One texture filled from memory (not zeroed), one over memory with no page mapped (zeroed).
            Tile(description, mappedCpu, [Pattern(Size, 21), Pattern(Size / 2, 22)]);
            using var filled = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
            CreateView(device, mappedGpu, description, (nint)filled.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
            Assert.Equal(0, textures.Counters[GpuResourceEvent.UploadZeros]);

            using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
            CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);

            Assert.Equal(1, textures.Counters[GpuResourceEvent.UploadZeros]);
            Assert.All(probe.Read(Size, Size, 0, textures.Uploader.OrderBefore), texel => Assert.Equal(0u, texel));
            Assert.NotEqual(0UL, textures.Registry.Find((ulong)gpu)!.UploadedHash);
        }
        finally
        {
            PlacedTextureHeaps.Enabled = placed;
        }
    }

    /// <summary>
    /// A slot-70 view over reserved memory not mapped yet used to be a null descriptor for good; it now gets its texture,
    /// which the pages' mapping fills before the next submission.
    /// </summary>
    [Fact]
    public void A_view_made_before_its_pages_are_mapped_reads_them_once_they_are()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu, frames) = Reserved(test, mapped: false);
        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;

        using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
        CreateView(device, gpu, description, (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
        Assert.Equal(1, textures.Counters[GpuResourceEvent.ViewCreatedUnmapped]);
        Assert.Equal(0, textures.Counters[GpuResourceEvent.ViewNull]);

        byte[][] linear = [Pattern(Size, 15), Pattern(Size / 2, 16)];
        WriteFrames(test, description, frames, linear);
        var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");

        fixed (ulong* pages = frames)
        {
            Assert.Equal(cpu, map(cpu, (ulong)frames.Length, pages));
        }

        RunEmptyList(test, device);
        Assert.Equal(linear[0], probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
    }

    /// <summary>
    /// Textures for views over reserved memory with no page mapped stay within their budget (one boot made 226,732 and
    /// passed the working-set guard): past it such a view is a null descriptor; one over a mapped page is not counted.
    /// </summary>
    [Fact]
    public void Views_over_unmapped_memory_make_textures_only_within_their_budget()
    {
        using var test = TestRuntime.Create();
        var (_, gpu, _) = Reserved(test, mapped: false);
        var (_, mappedGpu, _) = Reserved(test, mapped: true);

        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;
        long budget = GpuTextures.UnmappedViewBudget;

        try
        {
            GpuTextures.UnmappedViewBudget = (long)RangeBytes / 2;
            using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
            nint handle = (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr;

            // The first page's texture fits; the second page's does not; a view over mapped memory is not counted.
            CreateView(device, gpu, description, handle);
            CreateView(device, gpu + (nint)(RangeBytes / 2), description, handle);
            CreateView(device, mappedGpu, description, handle);

            Assert.Equal(1, textures.Counters[GpuResourceEvent.ViewCreatedUnmapped]);
            Assert.Equal(1, textures.Counters[GpuResourceEvent.ViewUnmappedOverBudget]);
            Assert.Equal(1, textures.Counters[GpuResourceEvent.ViewNull]);

            Assert.NotNull(textures.Registry.Find((ulong)gpu));
            Assert.NotNull(textures.Registry.Find((ulong)mappedGpu));
            Assert.Contains("1 live over unmapped memory", textures.Registry.Summary, StringComparison.Ordinal);

            // The game maps the first range's pages: its texture no longer counts, and the second page's view fits now.
            var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");
            var allocate = (delegate* unmanaged<ulong, ulong*, ulong*, int>)test.Shim("xmem.dll", "XMemAllocatePhysicalPages");
            ulong page = 0;
            ulong count = 1;

            Assert.Equal(1, allocate(0, &count, &page));
            nint cpu = test.Runtime.XMemPhysical.CpuAddress(gpu);
            Assert.Equal(cpu, map(cpu, 1, &page));

            Assert.Equal(0, textures.UnmappedViewBytes);
            CreateView(device, gpu + (nint)(RangeBytes / 2), description, handle);
            Assert.Equal(2, textures.Counters[GpuResourceEvent.ViewCreatedUnmapped]);
        }
        finally
        {
            GpuTextures.UnmappedViewBudget = budget;
        }
    }

    /// <summary>
    /// A view the budget refuses is a null view only until a page under it is mapped: the next submission writes its
    /// descriptor, and a copy of it made meanwhile, over the texture made then. It used to stay null for as long as the
    /// game kept it (0 to 1,007 views of one load, by its timing), where the console reads the memory.
    /// </summary>
    [Fact]
    public void A_view_past_the_budget_is_written_once_a_page_under_it_is_mapped()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu, frames) = Reserved(test, mapped: false);
        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;
        long budget = GpuTextures.UnmappedViewBudget;

        try
        {
            GpuTextures.UnmappedViewBudget = 0;
            using var probe = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
            using var copy = new TextureProbe(test.Runtime.D3D12X.Objects.DesktopDevice);
            nint handle = (nint)probe.Heap.GetCPUDescriptorHandleForHeapStart().Ptr;
            nint copied = (nint)copy.Heap.GetCPUDescriptorHandleForHeapStart().Ptr;

            CreateView(device, gpu, description, handle);
            CopyView(device, copied, handle);

            Assert.Equal(1, textures.Counters[GpuResourceEvent.ViewDeferred]);
            Assert.Equal(2, textures.Views.Deferred.Count);
            Assert.Null(textures.Registry.Find((ulong)gpu));
            Assert.All(probe.Read(Size, Size, 0), texel => Assert.Equal(0u, texel));

            byte[][] linear = [Pattern(Size, 17), Pattern(Size / 2, 18)];
            WriteFrames(test, description, frames, linear);
            var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");

            fixed (ulong* pages = frames)
            {
                Assert.Equal(cpu, map(cpu, (ulong)frames.Length, pages));
            }

            RunEmptyList(test, device);

            Assert.Equal(2, textures.Counters[GpuResourceEvent.ViewDeferredWritten]);
            Assert.Equal(0, textures.Views.Deferred.Count);
            Assert.Contains("0 left null with a page mapped", textures.MemorySummary, StringComparison.Ordinal);
            Assert.Equal(linear[0], probe.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
            Assert.Equal(linear[0], copy.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        }
        finally
        {
            GpuTextures.UnmappedViewBudget = budget;
        }
    }

    /// <summary>
    /// A deferred view ends when the game writes its descriptor anew, or makes a texture of another shape at its address
    /// (the memory went to something else): neither descriptor is written when the pages are mapped.
    /// </summary>
    [Fact]
    public void A_deferred_view_the_game_replaced_is_not_written_later()
    {
        using var test = TestRuntime.Create();
        var (cpu, gpu, frames) = Reserved(test, mapped: false);
        var (mappedCpu, mappedGpu, _) = Reserved(test, mapped: true);

        var device = new XboxDevice(test);
        var description = Description();
        var textures = test.Runtime.D3D12X.Textures;
        long budget = GpuTextures.UnmappedViewBudget;

        try
        {
            GpuTextures.UnmappedViewBudget = 0;
            nint desktop = test.Runtime.D3D12X.Objects.DesktopDevice;
            using var rewritten = new TextureProbe(desktop);
            using var replaced = new TextureProbe(desktop);
            using var other = new TextureProbe(desktop);
            nint rewrittenHandle = (nint)rewritten.Heap.GetCPUDescriptorHandleForHeapStart().Ptr;

            // Two descriptors wait for the range; the game writes a view of other memory over the first.
            byte[][] linear = [Pattern(Size, 31), Pattern(Size / 2, 32)];
            Tile(description, mappedCpu, linear);
            CreateView(device, gpu, description, rewrittenHandle);
            CreateView(device, gpu, description, (nint)replaced.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
            CreateView(device, mappedGpu, description, rewrittenHandle);
            Assert.Equal(1, textures.Views.Deferred.Count);

            // It maps the range and makes a texture of another shape there: the second view's memory is that one's now.
            var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");

            fixed (ulong* pages = frames)
            {
                Assert.Equal(cpu, map(cpu, (ulong)frames.Length, pages));
            }

            var half = description;
            half.Height = Size / 2;
            CreateView(device, gpu, half, (nint)other.Heap.GetCPUDescriptorHandleForHeapStart().Ptr);
            RunEmptyList(test, device);

            Assert.Equal(1, textures.Counters[GpuResourceEvent.ViewDeferredDropped]);
            Assert.Equal(0, textures.Counters[GpuResourceEvent.ViewDeferredWritten]);
            Assert.Equal(0, textures.Views.Deferred.Count);
            Assert.All(replaced.Read(Size, Size, 0, textures.Uploader.OrderBefore), texel => Assert.Equal(0u, texel));
            Assert.Equal(linear[0], rewritten.Read(Size, Size, 0, textures.Uploader.OrderBefore).SelectMany(BitConverter.GetBytes).ToArray());
        }
        finally
        {
            GpuTextures.UnmappedViewBudget = budget;
        }
    }

    [Fact]
    public void A_console_sampler_desc_becomes_the_desktop_sampler_it_describes()
    {
        var console = new ConsoleSamplerDescription
        {
            MagFilter = 2, MinFilter = 1, MipFilter = 2, AddressU = 1, AddressV = 3, AddressW = 4,
            MinLod = 1, MaxLod = 9, MipLodBias = -0.5f, MaxAnisotropy = 0, ComparisonFunc = 4,
        };
        console.Border[3] = 1;

        var desktop = ConsoleSamplers.ToDesktop(console);

        // D3D12_FILTER_COMPARISON_MIN_POINT_MAG_LINEAR_MIP_LINEAR: comparison reduction, mag and mip linear.
        Assert.Equal(0x80 | 0x4 | 0x1, desktop.Filter);
        Assert.Equal((1, 3, 4), (desktop.AddressU, desktop.AddressV, desktop.AddressW));
        Assert.Equal((1f, 9f, -0.5f), (desktop.MinLod, desktop.MaxLod, desktop.MipLodBias));
        Assert.Equal((1, 4, 1f), (desktop.MaxAnisotropy, desktop.ComparisonFunc, desktop.Border[3]));

        var anisotropic = new ConsoleSamplerDescription { MagFilter = 3, MinFilter = 3, MaxAnisotropy = 8, ComparisonFunc = 1 };
        Assert.Equal(0x55, ConsoleSamplers.ToDesktop(anisotropic).Filter);
        Assert.Equal(8, ConsoleSamplers.ToDesktop(anisotropic).MaxAnisotropy);
    }

    /// <summary>The game's streaming pattern: a CPU range, then a GPU-only range of the same size, pages mapped into the first.</summary>
    private static (nint Cpu, nint Gpu) AliasedPages(TestRuntime test)
    {
        var virtualAlloc = (delegate* unmanaged<nint, nuint, uint, ulong, uint, nint>)test.Shim("xmem.dll", "XMemVirtualAlloc");
        var allocate = (delegate* unmanaged<ulong, ulong*, ulong*, int>)test.Shim("xmem.dll", "XMemAllocatePhysicalPages");
        var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");

        nint cpu = virtualAlloc(0, (nuint)RangeBytes, Reserve64K, 0x21, CpuReadWrite);
        nint gpu = virtualAlloc(0, (nuint)RangeBytes, Reserve64K, 0x3, GpuOnly);
        ulong* pages = stackalloc ulong[2];
        ulong count = 2;
        Assert.Equal(1, allocate(0, &count, pages));
        Assert.Equal(cpu, map(cpu, 2, pages));

        return (cpu, gpu);
    }

    /// <summary>As <see cref="AliasedPages"/>, with the two physical pages' frames, mapped into the CPU range or not yet.</summary>
    private static (nint Cpu, nint Gpu, ulong[] Frames) Reserved(TestRuntime test, bool mapped)
    {
        var virtualAlloc = (delegate* unmanaged<nint, nuint, uint, ulong, uint, nint>)test.Shim("xmem.dll", "XMemVirtualAlloc");
        var allocate = (delegate* unmanaged<ulong, ulong*, ulong*, int>)test.Shim("xmem.dll", "XMemAllocatePhysicalPages");
        var map = (delegate* unmanaged<nint, ulong, ulong*, nint>)test.Shim("xmem.dll", "XMemMapPhysicalPages");

        nint cpu = virtualAlloc(0, (nuint)RangeBytes, Reserve64K, 0x21, CpuReadWrite);
        nint gpu = virtualAlloc(0, (nuint)RangeBytes, Reserve64K, 0x3, GpuOnly);
        var frames = new ulong[2];
        ulong count = 2;

        fixed (ulong* pages = frames)
        {
            Assert.Equal(1, allocate(0, &count, pages));

            if (mapped)
            {
                Assert.Equal(cpu, map(cpu, 2, pages));
            }
        }

        return (cpu, gpu, frames);
    }

    /// <summary>The mips tiled as the console lays them out, written into <paramref name="frames"/> as a page-list DirectStorage request does.</summary>
    private static void WriteFrames(TestRuntime test, ResourceDescription description, ulong[] frames, byte[][] mips)
    {
        var tiled = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)RangeBytes);

        try
        {
            Tile(description, (nint)tiled, mips);

            fixed (ulong* pages = frames)
            {
                Assert.True(test.Runtime.XMemPhysical.WriteFrames(pages, 0, new ReadOnlySpan<byte>(tiled, (int)RangeBytes)));
            }
        }
        finally
        {
            System.Runtime.InteropServices.NativeMemory.Free(tiled);
        }
    }

    /// <summary>A submission of an empty direct list on the device's queue (ExecuteCommandLists refreshes textures first).</summary>
    private static void RunEmptyList(TestRuntime test, XboxDevice device)
    {
        nint list = device.DirectList();
        Assert.Equal(0, ((delegate* unmanaged<nint, int>)XboxDevice.Vtable(list)[CloseSlot])(list));
        device.Run(list);

        // The refresh worker takes what the submission queued; a test reads after it is done.
        test.Runtime.D3D12X.Textures.Writes.Flush(test.Runtime.D3D12X.Objects.DesktopDevice);
    }

    /// <summary>A registry entry over 0x1000 bytes at <paramref name="address"/>, holding its own reference on a desktop buffer.</summary>
    private static GpuTexture Texture(TestRuntime test, XboxDevice device, ulong address)
    {
        nint desktop = test.Runtime.D3D12X.Objects.Unwrap(device.Buffer(DefaultHeap, Size, 0));
        _ = ((delegate* unmanaged<nint, uint>)XboxDevice.Vtable(desktop)[1])(desktop);

        return new GpuTexture(address, Description(), desktop, Rgba8Unorm, 0, false, new XgSurface { Size = TextureBytes });
    }

    private static ResourceDescription Description()
    {
        var description = new ResourceDescription
        {
            Dimension = Texture2D, Width = Size, Height = Size, DepthOrArraySize = 1, MipLevels = Mips,
            Format = Rgba8Unorm, SampleCount = 1,
        };
        description.Layout = (int)(XgSwizzleModes.ModeBase | XgSwizzleModes.Suggest(Size * Size * sizeof(uint)));

        return description;
    }

    private static nint PlaceTexture(XboxDevice device, nint address, ResourceDescription description)
    {
        var iid = new Guid("696442be-a72e-4059-bc79-5b5c98040fad");
        nint resource = 0;
        var create = (delegate* unmanaged<nint, nint, ResourceDescription*, uint, void*, Guid*, nint*, int>)XboxDevice.Vtable(device.Device)[133];
        Assert.Equal(0, create(device.Device, address, &description, ShaderResourceLayout, null, &iid, &resource));

        return resource;
    }

    /// <summary>Device slot 70 with the game's view desc: the desktop Texture2D SRV desc and the address at +0x28.</summary>
    private static void CreateView(XboxDevice device, nint address, ResourceDescription description, nint handle)
    {
        var view = new AddressViewDescription { Format = Rgba8Unorm, ViewDimension = SrvTexture2D, Address = (ulong)address };
        var words = (int*)&view;
        words[2] = DefaultComponentMapping;
        words[TextureMipLevelsWord] = Mips;
        var create = (delegate* unmanaged<nint, ResourceDescription*, AddressViewDescription*, nint, void>)XboxDevice.Vtable(device.Device)[70];
        create(device.Device, &description, &view, handle);
    }

    /// <summary>The game copies the view descriptor at <paramref name="source"/> to <paramref name="destination"/> (device slot 24).</summary>
    private static void CopyView(XboxDevice device, nint destination, nint source)
    {
        var copy = (delegate* unmanaged<nint, uint, nint, nint, int, void>)XboxDevice.Vtable(device.Device)[XboxDescriptorMethods.CopyDescriptorsSimpleSlot];
        copy(device.Device, 1, destination, source, 0);
    }

    private static void Tile(ResourceDescription description, nint memory, byte[][] mips)
    {
        var xg = new XgResourceDesc
        {
            Dimension = Texture2D, Width = Size, Height = Size, DepthOrArraySize = 1, MipLevels = Mips,
            Format = Rgba8Unorm, SampleCount = 1, Layout = (uint)description.Layout,
        };
        XgLayoutBuilder.Build(xg, out var surface);
        Assert.True(surface.Size <= RangeBytes);

        for (int mip = 0; mip < Mips; mip++)
        {
            uint pitch = (uint)(Size >> mip) * sizeof(uint);

            fixed (byte* linear = mips[mip])
            {
                Assert.Equal(0, XgCopier.Into(surface, (byte*)memory, 0, (uint)mip, linear, pitch, pitch * (uint)(Size >> mip)));
            }
        }
    }

    /// <summary>D3D12_TEXTURE_COPY_LOCATION: a subresource index (0 here) or a placed footprint.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CopyLocation
    {
        public nint Resource;
        public int Type;
        public ulong Offset;
        public int Format;
        public uint Width;
        public uint Height;
        public uint Depth;
        public uint RowPitch;
    }

    /// <summary>The references <paramref name="resource"/> has now.</summary>
    private static int References(nint resource)
    {
        System.Runtime.InteropServices.Marshal.AddRef(resource);

        return System.Runtime.InteropServices.Marshal.Release(resource);
    }

    private static byte[] Pattern(int extent, int seed)
    {
        var bytes = new byte[extent * extent * sizeof(uint)];

        for (int index = 0; index < bytes.Length; index++)
        {
            bytes[index] = (byte)((index * 7) + (index / 251) + (seed * 31));
        }

        return bytes;
    }
}
