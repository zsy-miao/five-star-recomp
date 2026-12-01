// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Graphics;
using FiveStar.Graphics.Rendering;
using FiveStar.Loader.Shims.D3D12X.DebugLayer;
using FiveStar.Loader.Tests.Support;
using Vortice.Direct3D12;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// --gpu-timings on WARP: a list's passes (split at a render-target change, a draw/dispatch switch or another compute
/// pipeline) get a timestamp each, the list's Close resolves them, and once the submission's fence passed they are summed per queue and pass,
/// named by their first pipeline.
/// </summary>
[Collection(TimingState.Name)]
public sealed class GpuTimingsTests
{
    private const nint List = 0x1000;
    private const nint Culling = 1;
    private const nint Lighting = 2;
    private const nint Tracing = 3;
    private const nint Ground = 4;

    [Fact]
    public void A_pass_is_named_by_its_first_program_without_container_and_hash()
    {
        Assert.Equal("meshlet_culling~CS_BatchCullPreSkinnedMeshlets", GpuTimings.PassName("sgd1_0c3d9198_t3c_meshlet_culling~CS_BatchCullPreSkinnedMeshlets_b589f3cd_Wrapped"));
        Assert.Equal("PS_DeferredPedTexturedNC", GpuTimings.PassName("sgd1_06d9436f_t32_PS_DeferredPedTexturedNC_1778b45a_Wrapped + sgd1_0184d13e_t41_MS_VS_PedTransformPreSkinD_1778b45a_Wrapped"));
        Assert.Equal("none", GpuTimings.PassName("none"));
    }

    [Fact]
    public void The_queues_work_is_merged_into_the_time_some_queue_was_busy_and_the_time_it_spanned()
    {
        // Two queues overlapping from 10 to 30 and 20 to 50, a third alone from 70 to 80: busy 50 of 70.
        List<(long Start, long End)> spans = [(70, 80), (20, 50), (10, 30), (25, 35)];

        Assert.Equal((50L, 70L), GpuTimings.Union(spans));
        Assert.Equal((0L, 0L), GpuTimings.Union([]));
    }

    [WarpFact]
    public void Each_pass_of_a_list_is_timed_and_summed_by_its_first_pipeline()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);

        try
        {
            Run(gpu.Device);
        }
        finally
        {
            GpuTimings.Detach();
            GpuTimings.Name = Shims.D3D12X.QueueProgress.PipelineName;
        }
    }

    [WarpFact]
    public void With_pipelines_every_pipeline_change_is_timed_and_the_top_pipelines_are_listed()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);

        try
        {
            GpuTimings.Detach();
            GpuTimings.Enable(true, perPipeline: true);
            GpuTimings.Attach(gpu.Device.NativePointer, null);
            GpuTimings.Name = Name;

            using var context = new CommandContext(gpu.Device);
            using var queue = gpu.Device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
            using var fence = gpu.Device.CreateFence(1);
            nint list = context.List.NativePointer;

            // One pass (no target change) of two graphics pipelines in turn: three runs, two pipelines.
            GpuTimings.Work(List, list, compute: false, Lighting);
            GpuTimings.Work(List, list, compute: false, Ground);
            GpuTimings.Work(List, list, compute: false, Lighting);
            GpuTimings.BeforeClose(List, list);
            context.ExecuteAndWait();

            GpuTimings.Executed(1, queue.NativePointer, fence.NativePointer, 1, [List]);
            GpuTimings.CollectNow();
            string report = GpuTimings.Report(1);

            Assert.Contains("(pipeline runs by first program: ", report, StringComparison.Ordinal);
            Assert.Contains("; top pipelines, all queues: ", report, StringComparison.Ordinal);
            Assert.Contains("PS_Light + VS_Light ", report, StringComparison.Ordinal);
            Assert.Contains("PS_Ground + MS_VS_Ground ", report, StringComparison.Ordinal);
            Assert.Contains("0 with more than 1023 passes", report, StringComparison.Ordinal);
        }
        finally
        {
            GpuTimings.Detach();
            GpuTimings.Name = Shims.D3D12X.QueueProgress.PipelineName;
        }
    }

    [WarpFact]
    public void Timing_a_pass_allocates_nothing_on_the_game_thread()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);

        try
        {
            GpuTimings.Detach();
            GpuTimings.Enable(true);
            GpuTimings.Attach(gpu.Device.NativePointer, null);

            using var context = new CommandContext(gpu.Device);
            nint list = context.List.NativePointer;
            GpuTimings.Reset(List);
            Passes(list);

            // Called before every draw, dispatch and indirect execution: no allocation per call.
            GpuTimings.Reset(List);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Passes(list);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            GpuTimings.BeforeClose(List, list);
            context.ExecuteAndWait();
        }
        finally
        {
            GpuTimings.Detach();
        }
    }

    /// <summary>
    /// The load that once left most recordings untimed (2,048 blocks, each busy for 2 s): 5,000 recordings a frame on
    /// lists the game resets and records anew, each frame submitted while the one before is unread, so 25,000 recordings
    /// pass through 16,384 blocks with 10,000 in flight. A list recorded once and submitted with every frame keeps its
    /// block all along: handed to another recording, its timestamps would land in that one's sums.
    /// </summary>
    [WarpFact]
    public void Every_recording_of_heavy_frames_is_timed_and_a_list_submitted_again_keeps_its_block()
    {
        // Released after the timings let go of them (Detach): the collecting thread asks the fence.
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);
        using var context = new CommandContext(gpu.Device);
        using var queue = gpu.Device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
        using var fence = gpu.Device.CreateFence(0);

        try
        {
            GpuTimings.Detach();
            GpuTimings.Enable(true);
            GpuTimings.Attach(gpu.Device.NativePointer, null);
            GpuTimings.Name = Name;
            Record(Kept, context.List.NativePointer);

            for (ulong frame = 1; frame <= HeavyFrames; frame++)
            {
                HeavyFrame(context, queue, fence, frame);
            }

            fence.Signal(HeavyFrames);
            GpuTimings.CollectNow();

            Assert.Equal(0L, GpuTimings.Missed);
            Assert.Equal((long)HeavyFrames * (RecordingsPerFrame + 1), GpuTimings.Timed);
            Assert.Null(GpuTimings.Incomplete);
            Assert.Contains("; 0 recordings without a free block, 0 read after their block was reused, 0 with timestamps out of order, ", GpuTimings.Report(HeavyFrames), StringComparison.Ordinal);
        }
        finally
        {
            GpuTimings.Detach();
            GpuTimings.Name = Shims.D3D12X.QueueProgress.PipelineName;
        }
    }

    /// <summary>
    /// More recordings in flight than there are blocks (their fence never passes): the next one is not timed, which the
    /// report says and the boot's last warning repeats, so a gap in the timings cannot pass for GPU idle time again.
    /// </summary>
    [WarpFact]
    public void A_recording_without_a_free_block_is_counted_and_warned_about()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);
        using var context = new CommandContext(gpu.Device);
        using var queue = gpu.Device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
        using var fence = gpu.Device.CreateFence(0);

        try
        {
            GpuTimings.Detach();
            GpuTimings.Enable(true, perPipeline: true);
            GpuTimings.Attach(gpu.Device.NativePointer, null);
            GpuTimings.Name = Name;

            for (int i = 0; i < PipelineBlocks + 1; i++)
            {
                GpuTimings.Reset(List);
                Record(List, context.List.NativePointer);
                GpuTimings.Executed(1, queue.NativePointer, fence.NativePointer, ulong.MaxValue - 1, [List]);
            }

            context.ExecuteAndWait();
            GpuTimings.CollectNow();

            Assert.Equal(1L, GpuTimings.Missed);
            Assert.StartsWith("[gpu] timings incomplete: 1 recordings got no timings (0 did)", GpuTimings.Incomplete, StringComparison.Ordinal);
            Assert.EndsWith("; NOT EVERY RECORDING WAS TIMED: these times are lower bounds", GpuTimings.Report(1), StringComparison.Ordinal);
        }
        finally
        {
            GpuTimings.Detach();
            GpuTimings.Name = Shims.D3D12X.QueueProgress.PipelineName;
        }
    }

    /// <summary>
    /// A list of the loader's own (a texture upload on its own queue) is one pass on that queue's number: untimed, its
    /// GPU time showed only as a game pass taking longer.
    /// </summary>
    [WarpFact]
    public void A_list_of_the_loaders_own_is_a_pass_on_its_own_queue()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);
        using var context = new CommandContext(gpu.Device);
        using var queue = gpu.Device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
        using var fence = gpu.Device.CreateFence(1);

        try
        {
            GpuTimings.Detach();
            GpuTimings.Enable(true);
            GpuTimings.Attach(gpu.Device.NativePointer, null);
            nint list = context.List.NativePointer;

            GpuTimings.OwnBegin(list, GpuTimings.UploadPass);
            GpuTimings.OwnEnd(list);
            context.ExecuteAndWait();
            GpuTimings.OwnExecuted(GpuTimings.UploadQueue, queue.NativePointer, fence.NativePointer, 1, list);
            GpuTimings.CollectNow();

            Assert.Contains("queue #101 busy ", GpuTimings.Report(1), StringComparison.Ordinal);
            Assert.Equal(1L, GpuTimings.Timed);
        }
        finally
        {
            GpuTimings.Detach();
        }
    }

    /// <summary>
    /// A recording of copies only is a "(copies)" pass: without a timestamp its GPU time showed nowhere but in the
    /// passes other queues had open. Copies before the first work are that pass too; later ones stay in their pass.
    /// </summary>
    [WarpFact]
    public void Copies_before_a_recordings_first_work_are_a_pass_of_their_own()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);
        using var context = new CommandContext(gpu.Device);
        using var queue = gpu.Device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
        using var fence = gpu.Device.CreateFence(1);

        try
        {
            GpuTimings.Detach();
            GpuTimings.Enable(true);
            GpuTimings.Attach(gpu.Device.NativePointer, null);
            GpuTimings.Name = Name;
            nint list = context.List.NativePointer;

            GpuTimings.Copy(List, list);
            GpuTimings.Copy(List, list);
            GpuTimings.Work(List, list, compute: true, Culling);
            GpuTimings.Copy(List, list);
            GpuTimings.BeforeClose(List, list);
            context.ExecuteAndWait();

            GpuTimings.Executed(1, queue.NativePointer, fence.NativePointer, 1, [List]);
            GpuTimings.CollectNow();
            string report = GpuTimings.Report(1);

            Assert.Contains("(copies) ", report, StringComparison.Ordinal);
            Assert.Contains("meshlet_culling~CS_Cull ", report, StringComparison.Ordinal);
        }
        finally
        {
            GpuTimings.Detach();
            GpuTimings.Name = Shims.D3D12X.QueueProgress.PipelineName;
        }
    }

    private const int HeavyFrames = 5;
    private const int RecordingsPerFrame = 5000;
    private const int RecycledLists = 64;

    /// <summary>The blocks with <c>--gpu-timings-pipelines</c>: 16,384 blocks of 256 queries as blocks of 1,024.</summary>
    private const int PipelineBlocks = 4096;

    /// <summary>A list recorded once and submitted with every frame, and the first of the lists reset for every recording.</summary>
    private const nint Kept = 0x2000;
    private const nint Recycled = 0x3000;

    /// <summary>
    /// One frame: its recordings and the kept list submitted to end at fence value <paramref name="frame"/>, executed,
    /// and the frame before read (its fence value passes only now).
    /// </summary>
    private static void HeavyFrame(CommandContext context, ID3D12CommandQueue queue, ID3D12Fence fence, ulong frame)
    {
        for (int i = 0; i < RecordingsPerFrame; i++)
        {
            nint recycled = Recycled + (i % RecycledLists);
            GpuTimings.Reset(recycled);
            Record(recycled, context.List.NativePointer);
            GpuTimings.Executed(1, queue.NativePointer, fence.NativePointer, frame, [recycled]);
        }

        GpuTimings.Executed(1, queue.NativePointer, fence.NativePointer, frame, [Kept]);
        context.ExecuteAndWait();
        fence.Signal(frame - 1);
        GpuTimings.CollectNow();
    }

    /// <summary>One recording of two passes into the desktop list <paramref name="list"/>, closed.</summary>
    private static void Record(nint id, nint list)
    {
        GpuTimings.Work(id, list, compute: true, Culling);
        GpuTimings.Work(id, list, compute: false, Lighting);
        GpuTimings.BeforeClose(id, list);
    }

    [WarpFact]
    public void A_sampled_indirect_execution_reports_its_first_clamped_record()
    {
        using var gpu = GpuDevice.CreateWarp(debugLayer: false);

        try
        {
            GpuTimings.Detach();
            GpuTimings.Enable(true);
            GpuTimings.Attach(gpu.Device.NativePointer, null);
            WorkShapes.SettleMilliseconds = 0;
            using var context = new CommandContext(gpu.Device);
            using var scratch = Clamped(gpu.Device, context);

            // Two samples per pipeline and frame: the third execution of frame 1 is only counted.
            for (int execution = 0; execution < 3; execution++)
            {
                WorkShapes.Indirect(context.List.NativePointer, Tracing, Shims.D3D12X.IndirectClamp.DispatchKind, 1, scratch.NativePointer, ScratchRecord, 1);
            }

            context.ExecuteAndWait();
            string report = WorkShapes.Report(3, ["sr_tracing~CS_Trace"], pipeline => GpuTimings.PassName(Name(pipeline)));

            Assert.Equal("; work per frame: sr_tracing~CS_Trace: 1.0 indirect (up to 1 records; largest first record 4096 x 2 x 1 groups of 2 sampled)", report);
        }
        finally
        {
            WorkShapes.SettleMilliseconds = 2000;
            GpuTimings.Detach();
        }
    }

    /// <summary>Where the scratch holds the clamped record.</summary>
    private const ulong ScratchRecord = 256;

    /// <summary>A default buffer in COMMON holding the record 4096 x 2 x 1 at <see cref="ScratchRecord"/>, as a clamp leaves it.</summary>
    private static ID3D12Resource Clamped(ID3D12Device device, CommandContext context)
    {
        const int Bytes = 512;
        using var upload = device.CreateCommittedResource(new HeapProperties(HeapType.Upload), HeapFlags.None, ResourceDescription.Buffer(Bytes), ResourceStates.GenericRead);
        var scratch = device.CreateCommittedResource(new HeapProperties(HeapType.Default), HeapFlags.None, ResourceDescription.Buffer(Bytes), ResourceStates.Common);

        uint[] words = new uint[Bytes / sizeof(uint)];
        words[(ScratchRecord / sizeof(uint)) + 0] = 4096;
        words[(ScratchRecord / sizeof(uint)) + 1] = 2;
        words[(ScratchRecord / sizeof(uint)) + 2] = 1;
        upload.SetData(words);

        context.List.CopyBufferRegion(scratch, 0, upload, 0, Bytes);
        context.ExecuteAndWait();

        return scratch;
    }

    /// <summary>Compute, clamp and draw passes in turn (the first run also warms the code up).</summary>
    private static void Passes(nint list)
    {
        for (int pass = 0; pass < 100; pass++)
        {
            GpuTimings.Work(List, list, compute: true, Tracing);
            GpuTimings.Work(List, list, compute: true, GpuTimings.IndirectClampPipeline);
            GpuTimings.Work(List, list, compute: false, Lighting);
        }
    }

    private static void Run(ID3D12Device device)
    {
        // Whatever an earlier test left: no heap, no lists, no sums.
        GpuTimings.Detach();
        GpuTimings.Enable(true);
        GpuTimings.Attach(device.NativePointer, null);
        GpuTimings.Name = Name;

        using var context = new CommandContext(device);
        using var queue = device.CreateCommandQueue(new CommandQueueDescription(CommandListType.Direct));
        using var fence = device.CreateFence(1);
        nint list = context.List.NativePointer;

        // Dispatches of one pipeline are one pass; another compute pipeline, new targets and a draw begin the next, and a
        // split at a memory wait ends the pass before it (the queue waits there, not in the tracing pass).
        GpuTimings.Work(List, list, compute: true, Culling);
        WorkShapes.Dispatch(Culling, 4096, 1, 1);
        GpuTimings.Work(List, list, compute: true, Culling);
        WorkShapes.Dispatch(Culling, 0, 1, 1);

        GpuTimings.Work(List, list, compute: true, Tracing);
        GpuTimings.Split(List, list);
        GpuTimings.Work(List, list, compute: true, Tracing);

        // An indirect draw's argument clamp is a pass of its own before the draw's.
        GpuTimings.Targets(List);
        GpuTimings.Work(List, list, compute: true, GpuTimings.IndirectClampPipeline);
        GpuTimings.Work(List, list, compute: false, Lighting);
        GpuTimings.BeforeClose(List, list);
        context.ExecuteAndWait();

        GpuTimings.Executed(1, queue.NativePointer, fence.NativePointer, 1, [List]);
        GpuTimings.CollectNow();
        string report = GpuTimings.Report(2);

        Assert.Contains("queue #1 busy ", report, StringComparison.Ordinal);
        Assert.Contains("; all queues: some queue busy ", report, StringComparison.Ordinal);
        // Passes are listed by time; on WARP they may all take 0.00 ms, so their order is not asserted.
        Assert.Contains(" meshlet_culling~CS_Cull ", report.Replace("(", " ", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("sr_tracing~CS_Trace ", report, StringComparison.Ordinal);

        Assert.Contains("(memory wait) ", report, StringComparison.Ordinal);
        Assert.Contains("loader:indirect-clamp ", report, StringComparison.Ordinal);
        Assert.Contains("PS_Light ", report, StringComparison.Ordinal);
        Assert.DoesNotContain("VS_Light", report, StringComparison.Ordinal);

        // Work shapes of the passes shown: the dispatches' groups (no indirect execution in this list).
        Assert.Contains("; work per frame: ", report, StringComparison.Ordinal);
        Assert.Contains("meshlet_culling~CS_Cull: 1.0 dispatches, 2048 groups (largest 4096 x 1 x 1)", report, StringComparison.Ordinal);

        Assert.Contains("0 read after their block was reused", report, StringComparison.Ordinal);
        Assert.Contains("0 with more than 255 passes", report, StringComparison.Ordinal);
        Overflow(context, queue, fence);
    }

    /// <summary>300 compute passes: the block holds 255, and its last pass, which takes the rest, says so.</summary>
    private static void Overflow(CommandContext context, ID3D12CommandQueue queue, ID3D12Fence fence)
    {
        nint list = context.List.NativePointer;
        GpuTimings.Reset(List);
        nint[] alternating = [Culling, Tracing];

        for (int pass = 0; pass < 300; pass++)
        {
            GpuTimings.Work(List, list, compute: true, alternating[pass & 1]);
        }

        GpuTimings.BeforeClose(List, list);
        context.ExecuteAndWait();
        GpuTimings.Executed(1, queue.NativePointer, fence.NativePointer, 1, [List]);
        GpuTimings.CollectNow();
        string report = GpuTimings.Report(3);

        Assert.Contains("meshlet_culling~CS_Cull +rest ", report, StringComparison.Ordinal);
        Assert.Contains("1 with more than 255 passes", report, StringComparison.Ordinal);
    }

    private static string Name(nint pipeline)
    {
        if (pipeline == Culling)
        {
            return "sgd1_0c3d9198_t3c_meshlet_culling~CS_Cull_b589f3cd_Wrapped";
        }

        if (pipeline == Tracing)
        {
            return "sgd1_0f2178a6_t32_sr_tracing~CS_Trace_0fd13247_Wrapped";
        }

        if (pipeline == Ground)
        {
            return "sgd1_051dea7f_t32_PS_Ground_48fb7423_Wrapped + sgd1_0030535f_t41_MS_VS_Ground_e74ae427_Wrapped";
        }

        return "sgd2_1042914b_t32_PS_Light_a4ab6e63_Wrapped + sgd2_102f2093_t32_VS_Light_a4ab6e63_Wrapped";
    }
}
