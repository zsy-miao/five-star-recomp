// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using FiveStar.Graphics;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Pipelines;
using FiveStar.Loader.Tests.Support;
using FiveStar.Shaders.Hardware;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// The pipeline disk cache on D3D12 WARP: a pipeline one process built is loaded by the next at once, without a
/// stand-in, and segment files of another build are deleted.
/// </summary>
public sealed unsafe class D3D12XPipelineCacheTests
{
    private const string Compute = "groupshared uint g[8]; [numthreads(8, 1, 1)] void main(uint i : SV_GroupIndex) { g[i] = i; }";

    [DxcFact]
    public void A_pipeline_built_by_one_process_is_loaded_by_the_next_without_a_stand_in()
    {
        var folder = Directory.CreateTempSubdirectory("fivestar-psolib-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));

            var (first, firstSummary) = CreateOnce(folder.FullName, device2, root, program, description, TimeSpan.FromMinutes(1));
            var (second, secondSummary) = CreateOnce(folder.FullName, device2, root, program, description, TimeSpan.Zero);

            Assert.True(first, firstSummary);
            Assert.True(second, secondSummary);
            Assert.Contains("1 stored", firstSummary, StringComparison.Ordinal);
            Assert.Contains("1 loaded", secondSummary, StringComparison.Ordinal);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void A_held_ray_tracing_pipeline_is_a_stand_in_at_once_never_a_failed_creation()
    {
        // With a minute's budget a buildable pipeline comes back built; a held one failed its build within the budget and
        // the game got 0x80004005, which stalled its loading. It gets a stand-in that never builds.
        const string Name = "sgd1_0c075372_t41_deferred_tiled~CS_LaserLightShadowRaytracing_c3ab3042_Wrapped";
        var folder = Directory.CreateTempSubdirectory("fivestar-psohold-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            RayTracingPrograms.Note(Name, "#include \"rdna_bvh.hlsli\"", folder.FullName);
            var program = TranslatedProgram.Of(Name, HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));
            var log = new LoaderLog(new StringWriter(), null, false);

            var builds = new PipelineBuildQueue(1, PipelineBuildQueue.AnyTime);
            builds.Start();
            var standIns = new StandInPipelines(TimeSpan.FromMinutes(1), builds, builds, new OnceLog(log));
            var factory = new PipelineFactory(device2, root, new FixedProgramLibrary(program), new ProgramSignatures(folder.FullName), new OnceLog(log), null, standIns, null);
            var iid = DesktopDevice.PipelineStateIid;
            nint pipeline;

            Assert.Equal(0, factory.Compute(description, &iid, &pipeline));
            Assert.NotEqual(0, pipeline);
            Assert.Equal(0, standIns.Desktop(pipeline, out bool pending));
            Assert.True(pending);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void With_no_draws_every_pipeline_is_a_stand_in_that_never_builds()
    {
        var folder = Directory.CreateTempSubdirectory("fivestar-nodraws-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));
            var log = new LoaderLog(new StringWriter(), null, false);

            var builds = new PipelineBuildQueue(1, PipelineBuildQueue.AnyTime);
            builds.Start();
            var standIns = new StandInPipelines(TimeSpan.FromMinutes(1), builds, builds, new OnceLog(log));
            var factory = new PipelineFactory(device2, root, new FixedProgramLibrary(program), new ProgramSignatures(folder.FullName), new OnceLog(log), null, standIns, null);
            var iid = DesktopDevice.PipelineStateIid;
            nint pipeline;

            SkippedPipelines.All = true;

            try
            {
                // A buildable pipeline with a minute's budget: without --no-draws it comes back built.
                Assert.Equal(0, factory.Compute(description, &iid, &pipeline));
            }
            finally
            {
                SkippedPipelines.All = false;
            }

            Assert.NotEqual(0, pipeline);
            Assert.Equal(0, standIns.Desktop(pipeline, out bool pending));
            Assert.True(pending);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void A_journal_pipeline_prebuilt_at_device_creation_is_loaded_by_the_game_without_a_stand_in()
    {
        var folder = Directory.CreateTempSubdirectory("fivestar-prebuild-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));
            var target = new WarmTarget(0, null, description);

            var log = new LoaderLog(new StringWriter(), null, false);
            var warnings = new OnceLog(log);
            var builds = new PipelineBuildQueue(1, PipelineBuildQueue.AnyTime);
            builds.Start();

            var cache = PipelineLibraryCache.Open(folder.FullName, device2, log)!;
            Assert.True(cache.WaitForSegments(TimeSpan.FromMinutes(1)));
            var factory = new PipelineFactory(device2, root, new FixedProgramLibrary(program), new ProgramSignatures(folder.FullName), warnings, null, new StandInPipelines(TimeSpan.Zero, builds, builds, warnings), cache);
            var prebuild = new JournalPrebuild(factory, cache);

            var first = prebuild.Build(target);
            var again = prebuild.Build(target);
            cache.Dispose();

            // The game's next creation, with no time for a build, finds it cached.
            var (direct, summary) = CreateOnce(folder.FullName, device2, root, program, description, TimeSpan.Zero);

            Assert.Equal((PrebuildOutcome.Built, PrebuildOutcome.Cached), (first, again));
            Assert.True(direct, summary);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void A_pipeline_another_process_builds_after_this_one_opened_the_cache_is_loaded_after_a_refresh()
    {
        // A warm-up run beside the game: the game opened the folder first, the warm-up's segment comes later.
        var folder = Directory.CreateTempSubdirectory("fivestar-psojoin-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));

            var log = new LoaderLog(new StringWriter(), null, false);
            var warnings = new OnceLog(log);
            var builds = new PipelineBuildQueue(1, PipelineBuildQueue.AnyTime);
            builds.Start();

            var game = PipelineLibraryCache.Open(folder.FullName, device2, log)!;
            Assert.True(game.WaitForSegments(TimeSpan.FromMinutes(1)));
            var recipe = new PipelineFactory(device2, root, new FixedProgramLibrary(program), new ProgramSignatures(folder.FullName), warnings, null, new StandInPipelines(TimeSpan.Zero, builds, builds, warnings), game)
                .PrepareCompute(description)!;
            var key = recipe.Stream.Key;
            recipe.Stream.Dispose();

            var (built, summary) = CreateOnce(folder.FullName, device2, root, program, description, TimeSpan.FromMinutes(1));
            bool before = game.Contains(key);
            game.Refresh();
            bool after = game.Contains(key);
            game.Dispose();

            Assert.True(built, summary);
            Assert.False(before);
            Assert.True(after);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void A_built_pipeline_reaches_a_segment_file_within_seconds_without_a_clean_exit()
    {
        // A boot killed after a build: the next one (a second cache on the folder, the first never disposed meanwhile)
        // finds the pipeline. Segments were written once a minute, so a kill lost the boot's first minute of builds.
        var folder = Directory.CreateTempSubdirectory("fivestar-psoflush-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));
            var log = new LoaderLog(new StringWriter(), null, false);

            var (killed, factory) = CacheAndFactory(folder.FullName, device2, root, program, log);
            killed.StartSaving();
            Assert.Equal(PrebuildOutcome.Built, new JournalPrebuild(factory, killed).Build(new WarmTarget(0, null, description)));
            var key = Key(factory, description);
            var written = Stopwatch.StartNew();

            while (Directory.GetFiles(folder.FullName, "*" + PipelineLibraryFile.Extension).Length == 0 && written.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(100);
            }

            using (var next = PipelineLibraryCache.Open(folder.FullName, device2, log)!)
            {
                Assert.True(next.Contains(key), $"no segment after {written.Elapsed.TotalSeconds:F1} s");
            }

            Assert.True(written.Elapsed < TimeSpan.FromSeconds(15), $"written after {written.Elapsed.TotalSeconds:F1} s");
            killed.Dispose();
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void A_cached_pipeline_whose_segment_is_still_opening_is_loaded_after_a_wait_not_built_again()
    {
        // Each boot stored the 3 MB light-chain pipelines and the next compiled them again: asked for before the segment
        // holding them was open, the load answered E_PENDING and the build went to the driver.
        var folder = Directory.CreateTempSubdirectory("fivestar-psowait-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));
            var log = new LoaderLog(new StringWriter(), null, false);

            var (first, factory) = CacheAndFactory(folder.FullName, device2, root, program, log);
            Assert.Equal(PrebuildOutcome.Built, new JournalPrebuild(factory, first).Build(new WarmTarget(0, null, description)));
            using var stream = factory.PrepareCompute(description)!.Stream;
            first.Dispose();

            // Opened and asked at once, as a boot's first creations are: its segments are still being opened.
            using var next = PipelineLibraryCache.Open(folder.FullName, device2, log)!;
            var iid = DesktopDevice.PipelineStateIid;
            nint pipeline;

            Assert.Equal(0, next.LoadOrWait(stream, &iid, &pipeline, TimeSpan.FromMinutes(1)));
            DesktopDevice.Release(pipeline);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void A_pipeline_the_loader_builds_after_its_host_refused_is_stored_and_loaded_by_the_next_boot()
    {
        // An RTX 5090: the host's driver refused two light-chain compute pipelines out of memory in each of four boots,
        // the loader built them itself, and the next boot started the same host compile. The loader's own build is
        // stored like any other, and the next process loads it without starting a host.
        var folder = Directory.CreateTempSubdirectory("fivestar-psohost-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));
            var log = new LoaderLog(new StringWriter(), null, false);
            var asked = new StrongBox<int>();

            var (first, factory) = CacheAndFactory(folder.FullName, device2, root, program, log, RefusingHost(asked));
            Assert.Equal(PrebuildOutcome.Built, new JournalPrebuild(factory, first).Build(new WarmTarget(0, null, description)));
            Assert.Equal(1, asked.Value);
            Assert.Contains(" 1 stored", first.Summary, StringComparison.Ordinal);
            first.Dispose();

            var (next, later) = CacheAndFactory(folder.FullName, device2, root, program, log, RefusingHost(asked));
            var result = later.Build(later.PrepareCompute(description)!.Stream, DesktopDevice.PipelineStateIid, "cs");

            Assert.Equal((HResult.Ok, 1), (result.Hr, asked.Value));
            Assert.Contains(" 1 loaded", next.Summary, StringComparison.Ordinal);
            DesktopDevice.Release(result.Pipeline);
            next.Dispose();
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void A_pipeline_whose_host_the_driver_refused_goes_straight_to_the_loader_when_built_again()
    {
        // The water's temporal resolve on an RTX 5090: refused in the host after 12 s, then twice more after 1 s each. A
        // new host starts as the refused one did, so the builds again of that pipeline ask none (no cache here, so
        // every build compiles).
        var folder = Directory.CreateTempSubdirectory("fivestar-psorefused-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));

            var warnings = new OnceLog(new LoaderLog(new StringWriter(), null, false));
            var builds = new PipelineBuildQueue(1, PipelineBuildQueue.AnyTime);
            var asked = new StrongBox<int>();
            var standIns = new StandInPipelines(TimeSpan.Zero, builds, builds, warnings);
            var factory = new PipelineFactory(device2, root, new FixedProgramLibrary(program), new ProgramSignatures(folder.FullName), warnings, null, standIns, null) { Host = RefusingHost(asked), HostedPast = 0 };

            for (var build = 0; build < 3; build++)
            {
                var result = factory.Build(factory.PrepareCompute(description)!.Stream, DesktopDevice.PipelineStateIid, "cs");

                Assert.Equal(HResult.Ok, result.Hr);
                DesktopDevice.Release(result.Pipeline);
            }

            Assert.Equal(1, asked.Value);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void Journaled_pipelines_missing_from_the_cache_are_counted_and_followed_until_built()
    {
        var folder = Directory.CreateTempSubdirectory("fivestar-coverage-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));
            var target = new WarmTarget(0, null, description);
            var log = new LoaderLog(new StringWriter(), null, false);

            var (cache, factory) = CacheAndFactory(folder.FullName, device2, root, program, log);
            var coverage = new JournalCoverage(factory, cache, log);
            Assert.Equal(1, coverage.Check([target]));
            Assert.Equal((1, 0, 0), (coverage.Missing, coverage.Built, coverage.Unchecked));

            new JournalPrebuild(factory, cache).Build(target);
            Assert.Equal(1, coverage.Built);
            Assert.StartsWith("1 of 1 built and cached, 0 left", coverage.Progress(), StringComparison.Ordinal);
            cache.Dispose();
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [DxcFact]
    public void Loads_of_one_pipeline_from_many_threads_stay_whole_while_stores_seal_and_rewrite_its_segment()
    {
        // Several build threads load the same pipeline while the game loads, and the driver faulted in LoadPipeline: a
        // library's loads of one name must not overlap. Meanwhile stores and saves move the name from the active library
        // to a sealed segment and then to its mapped file.
        const int Loaders = 8;
        const int LoadsEach = 150;
        const int Saves = 20;
        var folder = Directory.CreateTempSubdirectory("fivestar-psostress-");

        try
        {
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var program = TranslatedProgram.Of("cs", HardwareStage.Compute, Compile(folder.FullName));
            var description = new ComputePipelineDescription(0, new ShaderSource(ShaderSourceKind.CacheCode, new byte[24]));
            var log = new LoaderLog(new StringWriter(), null, false);

            var (cache, factory) = CacheAndFactory(folder.FullName, device2, root, program, log);
            Assert.Equal(PrebuildOutcome.Built, new JournalPrebuild(factory, cache).Build(new WarmTarget(0, null, description)));
            var streams = Enumerable.Range(0, Loaders).Select(_ => factory.PrepareCompute(description)!.Stream).ToList();
            var failures = new System.Collections.Concurrent.ConcurrentBag<int>();
            nint kept = Load(cache, streams[0]);
            Assert.NotEqual(0, kept);

            var loaders = streams.Select(stream => new Thread(() => LoadRepeatedly(cache, stream, LoadsEach, failures))).ToList();
            var saver = new Thread(() =>
            {
                for (var index = 0; index < Saves; index++)
                {
                    _ = cache.Store(Guid.NewGuid().ToString("N"), kept);
                    cache.Save();
                }
            });

            loaders.ForEach(thread => thread.Start());
            saver.Start();
            loaders.ForEach(thread => thread.Join());
            saver.Join();

            DesktopDevice.Release(kept);
            streams.ForEach(stream => stream.Dispose());
            cache.Dispose();

            Assert.Empty(failures);
            Assert.True(Directory.GetFiles(folder.FullName, "*" + PipelineLibraryFile.Extension).Length >= 2);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Threads_holding_one_pipeline_name_take_turns_and_other_names_pass()
    {
        const int Threads = 8;
        const int Rounds = 2000;
        var gate = new PipelineNameGate();
        int inside = 0;
        int most = 0;

        var threads = Enumerable.Range(0, Threads).Select(_ => new Thread(() =>
        {
            for (var round = 0; round < Rounds; round++)
            {
                gate.Enter("same");
                int now = Interlocked.Increment(ref inside);
                InterlockedMax(ref most, now);
                Thread.SpinWait(20);
                Interlocked.Decrement(ref inside);
                gate.Exit("same");
            }
        })).ToList();

        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());

        // Another name is not held up by a thread holding the first.
        gate.Enter("first");
        var other = new Thread(() =>
        {
            gate.Enter("second");
            gate.Exit("second");
        });
        other.Start();
        bool passed = other.Join(TimeSpan.FromSeconds(10));
        gate.Exit("first");

        Assert.Equal(1, most);
        Assert.True(passed);
        Assert.Equal(0, gate.Held);
    }

    [Fact]
    public void A_segment_of_another_build_is_deleted()
    {
        var folder = Directory.CreateTempSubdirectory("fivestar-psolib-");

        try
        {
            var foreign = Path.Combine(folder.FullName, "old" + PipelineLibraryFile.Extension);
            File.WriteAllBytes(foreign, new byte[0x100]);
            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);

            using (PipelineLibraryCache.Open(folder.FullName, device2, new LoaderLog(new StringWriter(), null, false)))
            {
                Assert.False(File.Exists(foreign));
            }

            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_segment_of_this_build_with_other_root_signature_options_is_kept_and_one_of_another_format_deleted()
    {
        // A warm-up whose root signature was not the boots' (--user-data-constants, --mesh-launch) deleted all 302
        // segments the boots of the same build loaded, and the next boot built 3,183 pipelines again.
        var folder = Directory.CreateTempSubdirectory("fivestar-psoopts-");

        try
        {
            bool userConstants = Shims.D3D12X.Binding.UserDataConstants.Enabled;
            bool meshLaunch = Shims.D3D12X.MeshLaunch.Enabled;
            var boots = Segment(folder.FullName, "boots", PipelineLibraryCache.Salt(!userConstants, meshLaunch)!);
            var launch = Segment(folder.FullName, "launch", PipelineLibraryCache.Salt(userConstants, !meshLaunch)!);
            var stale = Segment(folder.FullName, "stale", System.Security.Cryptography.SHA256.HashData("fivestar pipeline cache 1"u8));

            using var device = GpuDevice.CreateWarp(debugLayer: false);
            var (device2, root) = DesktopObjects(device.Device.NativePointer);
            var log = new StringWriter();

            using (PipelineLibraryCache.Open(folder.FullName, device2, new LoaderLog(log, null, false)))
            {
                Assert.True(File.Exists(boots));
                Assert.True(File.Exists(launch));
                Assert.False(File.Exists(stale));
            }

            Assert.Contains("2 segment(s) of this build made with other root-signature options", log.ToString(), StringComparison.Ordinal);
            DesktopDevice.Release(root);
            DesktopDevice.Release(device2);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_segments_blob_stays_mapped_until_the_last_load_on_it_is_done()
    {
        // The cache's disposal at the end of a boot unmapped a segment under a build thread's load (issue #64).
        string file = Path.GetTempFileName();

        try
        {
            File.WriteAllBytes(file, [1, 2, 3, 4]);
            var map = MemoryMappedFile.CreateFromFile(file, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            var accessor = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* blob = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref blob);
            var view = new PipelineLibraryView(map, accessor, [], (nint)blob, 4);

            Assert.True(view.Enter());
            view.Dispose();
            Assert.True(view.Mapped);
            Assert.Equal(3, ((byte*)view.Blob)[2]);
            Assert.False(view.Enter());

            view.Exit();
            Assert.False(view.Mapped);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// One process's creation through a factory with the cache; true when the game got the desktop pipeline itself
    /// (a zero budget gives every build a stand-in, so only a cache hit returns the pipeline).
    /// </summary>
    private static (bool Direct, string Summary) CreateOnce(
        string folder, nint device2, nint root, TranslatedProgram program, ComputePipelineDescription description, TimeSpan budget)
    {
        var log = new LoaderLog(new StringWriter(), null, false);
        var warnings = new OnceLog(log);
        var builds = new PipelineBuildQueue(1, PipelineBuildQueue.AnyTime);
        builds.Start();

        var standIns = new StandInPipelines(budget, builds, builds, warnings);
        var cache = PipelineLibraryCache.Open(folder, device2, log)!;
        Assert.True(cache.WaitForSegments(TimeSpan.FromMinutes(1)));
        var factory = new PipelineFactory(device2, root, new FixedProgramLibrary(program), new ProgramSignatures(folder), warnings, null, standIns, cache);
        var iid = DesktopDevice.PipelineStateIid;
        nint pipeline;

        int hr = factory.Compute(description, &iid, &pipeline);
        var direct = hr == 0 && pipeline != 0 && standIns.Desktop(pipeline, out bool pending) == pipeline && !pending;

        if (direct)
        {
            DesktopDevice.Release(pipeline);
        }

        cache.Dispose();

        return (direct, cache.Summary);
    }

    /// <summary>A cache on <paramref name="folder"/> with its segments open, and a factory that builds into it.</summary>
    private static (PipelineLibraryCache Cache, PipelineFactory Factory) CacheAndFactory(string folder, nint device2, nint root, TranslatedProgram program, LoaderLog log, PipelineHost? host = null)
    {
        var warnings = new OnceLog(log);
        var builds = new PipelineBuildQueue(1, PipelineBuildQueue.AnyTime);
        builds.Start();

        var cache = PipelineLibraryCache.Open(folder, device2, log)!;
        Assert.True(cache.WaitForSegments(TimeSpan.FromMinutes(1)));
        var standIns = new StandInPipelines(TimeSpan.Zero, builds, builds, warnings);

        // With a host every pipeline counts as heavy, so the test's small program goes through it.
        long hostedPast = host is null ? CompileBudget.HeavyShaderBytes : 0;
        var factory = new PipelineFactory(device2, root, new FixedProgramLibrary(program), new ProgramSignatures(folder), warnings, null, standIns, cache) { Host = host, HostedPast = hostedPast };

        return (cache, factory);
    }

    /// <summary>A host whose driver refuses every build out of memory far below its limit; <paramref name="asked"/> counts them.</summary>
    private static PipelineHost RefusingHost(StrongBox<int> asked)
    {
        Func<DesktopStream, long, PipelineHostResult> refuse = (_, _) =>
        {
            Interlocked.Increment(ref asked.Value);

            return new PipelineHostResult(PipelineHostOutcome.DriverOutOfMemory, HResult.OutOfMemory, 232, 600L << 20);
        };

        return new PipelineHost(string.Empty) { Answer = refuse };
    }

    private static nint Load(PipelineLibraryCache cache, DesktopStream stream)
    {
        var iid = DesktopDevice.PipelineStateIid;
        nint pipeline;

        if (cache.Load(stream, &iid, &pipeline) != 0)
        {
            return 0;
        }

        return pipeline;
    }

    /// <summary>Loads <paramref name="stream"/> <paramref name="count"/> times, releasing each pipeline; failures go to <paramref name="failures"/>.</summary>
    private static void LoadRepeatedly(PipelineLibraryCache cache, DesktopStream stream, int count, System.Collections.Concurrent.ConcurrentBag<int> failures)
    {
        for (var index = 0; index < count; index++)
        {
            var iid = DesktopDevice.PipelineStateIid;
            nint pipeline;
            int hr = cache.Load(stream, &iid, &pipeline);

            if (hr != 0)
            {
                failures.Add(hr);

                continue;
            }

            DesktopDevice.Release(pipeline);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen = Volatile.Read(ref target);

        while (value > seen)
        {
            int was = Interlocked.CompareExchange(ref target, value, seen);

            if (was == seen)
            {
                return;
            }

            seen = was;
        }
    }

    private static string Key(PipelineFactory factory, ComputePipelineDescription description)
    {
        var recipe = factory.PrepareCompute(description)!;
        var key = recipe.Stream.Key;
        recipe.Stream.Dispose();

        return key;
    }

    /// <summary>An empty segment file made with <paramref name="salt"/> (header: FSPL, version 1, salt, no names, no blob).</summary>
    private static string Segment(string folder, string name, byte[] salt)
    {
        var bytes = new byte[0x100];
        "FSPL"u8.CopyTo(bytes);
        bytes[4] = 1;
        salt.CopyTo(bytes, 8);
        var path = Path.Combine(folder, name + PipelineLibraryFile.Extension);
        File.WriteAllBytes(path, bytes);

        return path;
    }

    private static (nint Device2, nint Root) DesktopObjects(nint device)
    {
        var iid = DesktopDevice.Device2Iid;
        nint device2, root;

        Assert.Equal(0, DesktopDevice.QueryInterface(device, &iid, &device2));
        Assert.Equal(0, BindlessRoot.Create(device, &root));

        return (device2, root);
    }

    private static byte[] Compile(string folder)
    {
        string input = Path.Combine(folder, "cs.hlsl");
        string output = Path.Combine(folder, "cs.dxil");
        File.WriteAllText(input, Compute);

        using var dxc = Process.Start(new ProcessStartInfo(PipelineFactAttribute.Dxc, ["-T", "cs_6_6", "-E", "main", "-Fo", output, input]) { RedirectStandardError = true })!;
        string errors = dxc.StandardError.ReadToEnd();
        dxc.WaitForExit();
        Assert.True(dxc.ExitCode == 0, errors);

        return File.ReadAllBytes(output);
    }
}
