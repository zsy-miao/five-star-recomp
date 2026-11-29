// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims;
using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Loader.Shims.D3D12X.DebugLayer;
using FiveStar.Loader.Tests.Support;
using Vortice.Direct3D12;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// --snapshot-self-check: a descriptor record the game writes after its table was mirrored, a user-data block written
/// over before its recording runs and the indirect records the argument clamp runs empty are found and counted.
/// </summary>
public sealed unsafe class SnapshotSelfCheckTests
{
    private const int CreateDescriptorHeapSlot = 14;
    private const int CreateRootSignatureSlot = 16;
    private const int DescriptorIncrementSlot = 15;
    private const int HeapCpuStartSlot = 9;
    private const int HeapGpuStartSlot = 10;
    private const int ListCloseSlot = 9;
    private const int ListSetHeapsSlot = 32;
    private const int ListSetComputeRootSlot = 33;
    private const int ListSetComputeTableSlot = 35;
    private const int MapSlot = 8;
    private const uint Views = 64;
    private const uint Stride = 12;
    private const int FullPass = 254;
    private const int RingAndMore = 70000;

    /// <summary>The game's main view heap: large enough for the ring's pages behind the CPU-only heaps.</summary>
    private const uint GameViews = 1245184;
    private const int CreateShaderResourceViewSlot = 18;
    private const int GatheredCalls = 20;

    [Fact]
    public void A_record_written_after_its_table_was_bound_is_stale_at_the_work_and_at_submission()
    {
        using var test = TestRuntime.Create();
        var lines = Begin();

        try
        {
            var device = new XboxDevice(test);
            var (heap, cpu, gpu, increment) = ViewHeap(device);
            var list = BoundList(device, heap, gpu);
            var queue = (XboxQueueObject*)device.Queue();

            // The game copies a V# into record 1 itself after the bind mirrored the table: the window still holds zeros.
            uint[] buffer = [5, 0x00100000, 6, 0x1104dfac];
            buffer.CopyTo(new Span<uint>((void*)(cpu + (nint)increment), buffer.Length));
            SnapshotSelfCheck.Work(list, compute: true);

            Assert.Equal(1, SnapshotFindings.Total(SnapshotCopy.TableRecords));
            Assert.Equal(0, SnapshotFindings.Total(SnapshotCopy.RecordsPastReach));
            Assert.Contains("table records stale in the window at the draw: 1 of 2 records from heap index 0; the first is record 1: title memory 00000005 00100000 00000006 1104dfac, mirrored 00000000", Assert.Single(lines), StringComparison.Ordinal);

            // Nothing mirrored it before the recording is submitted: the GPU reads the stale record. A second submission
            // without a Reset is the same recording again.
            SnapshotSelfCheck.Submitted((nint)list, queue);
            Assert.Equal(1, SnapshotFindings.Total(SnapshotCopy.TableRecordsAtSubmission));
            Assert.Equal(0, SnapshotFindings.Total(SnapshotCopy.RecordingRunAgain));

            ((delegate* unmanaged<nint, uint, ulong, void>)XboxDevice.Vtable((nint)list)[ListSetComputeTableSlot])((nint)list, 0, gpu);
            SnapshotSelfCheck.Submitted((nint)list, queue);
            Assert.Equal(1, SnapshotFindings.Total(SnapshotCopy.TableRecordsAtSubmission));
            Assert.Equal(1, SnapshotFindings.Total(SnapshotCopy.RecordingRunAgain));
        }
        finally
        {
            End();
        }
    }

    [Fact]
    public void With_mirror_at_submission_a_record_written_after_the_work_reaches_the_window()
    {
        using var test = TestRuntime.Create();
        SubmissionMirror.Enabled = true;

        try
        {
            var device = new XboxDevice(test);
            var (heap, cpu, gpu, increment) = ViewHeap(device);
            var list = BoundList(device, heap, gpu);
            var views = test.Runtime.D3D12X.DescriptorHeaps.Views!;

            // The game records a dispatch and fills record 1 of its table afterwards, as the console allows.
            SubmissionMirror.Work(list, compute: true);
            uint[] buffer = [5, 0x00100000, 6, 0x1104dfac];
            buffer.CopyTo(new Span<uint>((void*)(cpu + (nint)increment), buffer.Length));
            Assert.Equal(1u, views.Stale(0, Views, out _));

            SubmissionMirror.Submitted((nint)list);
            Assert.Equal(0u, views.Stale(0, Views, out _));
        }
        finally
        {
            SubmissionMirror.Enabled = false;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_ring_descriptor_still_named_by_its_record_is_kept_when_the_ring_comes_round(bool pinning)
    {
        using var test = TestRuntime.Create();
        DescriptorRing.Pinning = pinning;

        try
        {
            var device = new XboxDevice(test);
            var (_, table, _, increment) = ViewHeap(device, count: GameViews);
            var (_, staging, _, _) = ViewHeap(device, shaderVisible: false);

            nint desktop = test.Runtime.D3D12X.Objects.DesktopDevice;
            nint buffer = DesktopCalls.CreateBuffer(desktop, new FiveStar.Loader.Shims.D3D12X.Binding.HeapProperties { Type = FiveStar.Loader.Shims.D3D12X.Binding.HeapProperties.Upload }, 256, 0, XboxDevice.GenericRead);
            var view = BufferViewDescription.RawShaderResource(4);
            var create = (delegate* unmanaged<nint, nint, BufferViewDescription*, nint, void>)XboxDevice.Vtable(device.Device)[CreateShaderResourceViewSlot];

            // A material's view, written once into a CPU-only heap; the game copies its record into a table each frame.
            create(device.Device, buffer, &view, staging);
            System.Buffer.MemoryCopy((void*)staging, (void*)table, increment, increment);

            // The views of 70,000 draws go through another record: more than the ring holds.
            for (int draw = 0; draw < RingAndMore; draw++)
            {
                create(device.Device, buffer, &view, staging + (nint)increment);
            }

            // Without pinning the material's descriptor went to one of those views, and the table's copy names that.
            Assert.Equal(!pinning, test.Runtime.D3D12X.DescriptorHeaps.Views!.Recycled(0, test.Runtime.D3D12X.DescriptorHeaps.ViewRing!));
        }
        finally
        {
            DescriptorRing.Pinning = false;
        }
    }

    [Fact]
    public void A_user_data_block_the_ring_wrote_over_before_submission_is_found()
    {
        using var test = TestRuntime.Create();
        Begin();

        try
        {
            var device = new XboxDevice(test);
            var (heap, _, gpu, _) = ViewHeap(device);
            var list = BoundList(device, heap, gpu);
            var bindings = CommandListBindings.Of(list);
            var ring = test.Runtime.D3D12X.Bindings.Ring!;

            bindings->Compute[UserData.ComputeBase + 1] = 0x1234;
            SnapshotSelfCheck.Uploaded(list, true, ring.Upload(bindings->Compute, UserData.Used(bindings, true)), ring);
            SnapshotSelfCheck.Work(list, compute: true);
            Assert.Equal(0, SnapshotFindings.Total(SnapshotCopy.UserDataAtDraw));

            // Other lists take every block of the ring before this recording is submitted.
            uint* other = stackalloc uint[CommandListBindings.UserDataDwords];
            new Span<uint>(other, CommandListBindings.UserDataDwords).Fill(uint.MaxValue);

            for (uint block = 0; block < UserDataRing.Blocks; block++)
            {
                ring.Upload(other, CommandListBindings.UserDataDwords);
            }

            SnapshotSelfCheck.Submitted((nint)list, (XboxQueueObject*)device.Queue());
            Assert.Equal(1, SnapshotFindings.Total(SnapshotCopy.UserDataAtSubmission));
            Assert.Equal(1, SnapshotFindings.Total(SnapshotCopy.RingDistance));
        }
        finally
        {
            End();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Records_the_clamp_runs_empty_are_counted_by_cause(bool gathered, bool enhanced)
    {
        using var test = TestRuntime.Create();
        Begin();
        IndirectGather.Enabled = true;
        IndirectBatch.Enabled = !gathered;
        bool before = ClampBarriers.Enhanced;

        try
        {
            var device = new XboxDevice(test);
            var objects = ShimContext.Runtime.D3D12X.Objects;
            ClampBarriers.Requested = enhanced;
            ClampBarriers.Attach(objects.DesktopDevice);

            // Three dispatches of 2^26 work items each, one more than the budget of 2^27 holds, and one past the size cap.
            nint upload = device.Buffer(XboxDevice.UploadHeap, 256, XboxDevice.GenericRead);
            uint[] asked = [1024, 1024, 1, 1024, 1024, 1, 1024, 1024, 1, uint.MaxValue, uint.MaxValue, uint.MaxValue];
            asked.CopyTo(new Span<uint>(Map(upload), asked.Length));

            var list = (XboxObject*)device.DirectList();
            IndirectGather.Reset(list);
            var call = new IndirectCall(0x5190, IndirectClamp.DispatchKind, Stride, (uint)asked.Length / 3);

            if (gathered)
            {
                Assert.True(IndirectGather.Try(list, call, objects.Unwrap(upload), 0, 0, out _, out _));
            }
            else
            {
                Assert.True(IndirectBatch.Try(list, call, objects.Unwrap(upload), 0, 0, 0, out _, out _, out _));
            }

            Assert.Equal(0, ((delegate* unmanaged<nint, int>)XboxDevice.Vtable((nint)list)[ListCloseSlot])((nint)list));
            device.Run((nint)list);
            IndirectRefusals.SettleMilliseconds = 0;
            IndirectRefusals.Drain();

            Assert.Equal(1, SnapshotFindings.Total(SnapshotCopy.BudgetRefused));
            Assert.Equal(1, SnapshotFindings.Total(SnapshotCopy.CapEmptied));
        }
        finally
        {
            End();
            (IndirectGather.Enabled, IndirectBatch.Enabled) = (false, false);
            (ClampBarriers.Requested, ClampBarriers.Enhanced) = (false, before);
            IndirectGatherPrelude.Detach();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_record_is_charged_while_the_budget_has_room_however_many_charge_at_once(bool gathered)
    {
        using var test = TestRuntime.Create();
        Begin();
        (IndirectGather.Enabled, IndirectBatch.Enabled) = (true, !gathered);

        try
        {
            var device = new XboxDevice(test);
            var objects = ShimContext.Runtime.D3D12X.Objects;

            // Dispatches of one group each, a sliver of the budget of 2^27: 254 clamped by one batch pass, or 1,280 by
            // the passes of one gather prelude, which run side by side. With 64 tries a charge, the threads that lost
            // that many exchanges to the others ran their records empty (184 of the 254 on an RTX 4090).
            nint upload = device.Buffer(XboxDevice.UploadHeap, 4096, XboxDevice.GenericRead);
            new Span<uint>(Map(upload), FullPass * 3).Fill(1);

            var list = (XboxObject*)device.DirectList();
            IndirectGather.Reset(list);
            var call = new IndirectCall(0x5191, IndirectClamp.DispatchKind, Stride, FullPass / 2);

            for (int i = 0; gathered && i < GatheredCalls; i++)
            {
                Assert.True(IndirectGather.Try(list, call with { MaxCount = IndirectGather.MaxRecords }, objects.Unwrap(upload), 0, 0, out _, out _));
            }

            if (!gathered)
            {
                Assert.True(IndirectBatch.Try(list, call, objects.Unwrap(upload), 0, 0, 0, out _, out _, out bool opened));
                Assert.True(IndirectBatch.Try(list, call, objects.Unwrap(upload), Stride * (FullPass / 2), 0, 0, out _, out _, out bool again));
                Assert.True(opened && !again);
            }

            Assert.Equal(0, ((delegate* unmanaged<nint, int>)XboxDevice.Vtable((nint)list)[ListCloseSlot])((nint)list));
            device.Run((nint)list);
            IndirectRefusals.SettleMilliseconds = 0;
            IndirectRefusals.Drain();

            Assert.Equal(0, SnapshotFindings.Total(SnapshotCopy.BudgetRefused));
        }
        finally
        {
            End();
            (IndirectGather.Enabled, IndirectBatch.Enabled) = (false, false);
            IndirectGatherPrelude.Detach();
        }
    }

    [Fact]
    public void The_option_takes_a_count_and_pipeline_texts_and_is_off_without_it()
    {
        Assert.Null(new FiveStar.Loader.Host.CommandLineParser([]).Parse().SnapshotSelfCheck);
        Assert.False(SnapshotSelfCheck.Enabled);

        var settings = new FiveStar.Loader.Host.CommandLineParser(["--snapshot-self-check", "16,MS_VS_TransformD,PedTransform"]).Parse().SnapshotSelfCheck;
        Assert.Equal(16, settings!.Value.Every);
        Assert.Equal(["MS_VS_TransformD", "PedTransform"], settings.Value.Texts);
        Assert.Throws<FiveStar.Loader.Host.CommandLineException>(() => new FiveStar.Loader.Host.CommandLineParser(["--snapshot-self-check", "0"]).Parse());

        // Tables are mirrored again at submission unless told not to.
        Assert.True(new FiveStar.Loader.Host.CommandLineParser([]).Parse().MirrorAtSubmission);
        Assert.False(new FiveStar.Loader.Host.CommandLineParser(["--no-mirror-at-submission"]).Parse().MirrorAtSubmission);

        // The clamp's budget is 2^27 work items unless --indirect-work-budget gives another, compiled into its programs.
        Assert.Equal(IndirectClamp.DefaultWorkBudget, new FiveStar.Loader.Host.CommandLineParser([]).Parse().IndirectWorkBudget);
        Assert.Equal(1u << 31, new FiveStar.Loader.Host.CommandLineParser(["--indirect-work-budget", "2147483648"]).Parse().IndirectWorkBudget);
        Assert.Contains("ListBudget = 134217728u;", IndirectClamp.WithBudget("static const uint ListBudget = 1u << 27;"), StringComparison.Ordinal);
    }

    /// <summary>The check on for every work, its findings into the returned lines, the clamp's counters read only when a test asks.</summary>
    private static List<string> Begin()
    {
        var lines = new List<string>();
        SnapshotFindings.Clear();
        SnapshotFindings.Sink = lines.Add;
        SnapshotSelfCheck.Configure((1, []));
        IndirectRefusals.SettleMilliseconds = long.MaxValue;

        return lines;
    }

    private static void End()
    {
        SnapshotSelfCheck.Configure(null);
        IndirectRefusals.SettleMilliseconds = IndirectRefusals.DefaultSettleMilliseconds;
        SnapshotFindings.Sink = null;
        SnapshotFindings.Clear();
    }

    /// <summary>A direct list with the heap, the game's kind of root signature and its table at the heap's start bound for compute.</summary>
    private static XboxObject* BoundList(XboxDevice device, nint heap, ulong table)
    {
        nint list = device.DirectList();
        nint* heaps = stackalloc nint[] { heap };
        ((delegate* unmanaged<nint, uint, nint*, void>)XboxDevice.Vtable(list)[ListSetHeapsSlot])(list, 1, heaps);
        ((delegate* unmanaged<nint, nint, void>)XboxDevice.Vtable(list)[ListSetComputeRootSlot])(list, RootSignature(device));
        ((delegate* unmanaged<nint, uint, ulong, void>)XboxDevice.Vtable(list)[ListSetComputeTableSlot])(list, 0, table);

        return (XboxObject*)list;
    }

    private static (nint Heap, nint Cpu, ulong Gpu, uint Increment) ViewHeap(XboxDevice device, bool shaderVisible = true, uint count = Views)
    {
        int flags = shaderVisible ? 1 : 0;
        int* description = stackalloc int[] { 0, (int)count, flags, 0 };
        Guid iid = new("8efb471d-616c-4f49-90f7-127bb763fa51");
        nint heap = 0;
        Assert.Equal(0, ((delegate* unmanaged<nint, int*, Guid*, nint*, int>)XboxDevice.Vtable(device.Device)[CreateDescriptorHeapSlot])(device.Device, description, &iid, &heap));

        uint increment = ((delegate* unmanaged<nint, int, uint>)XboxDevice.Vtable(device.Device)[DescriptorIncrementSlot])(device.Device, 0);
        nint cpu = ((delegate* unmanaged<nint, nint>)XboxDevice.Vtable(heap)[HeapCpuStartSlot])(heap);
        ulong gpu = 0;

        if (shaderVisible)
        {
            gpu = (ulong)((delegate* unmanaged<nint, nint>)XboxDevice.Vtable(heap)[HeapGpuStartSlot])(heap);
        }

        return (heap, cpu, gpu, increment);
    }

    /// <summary>One table of an SRV and a UAV, created through device slot 16.</summary>
    private static nint RootSignature(XboxDevice device)
    {
        var table = new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1, 0), new DescriptorRange1(DescriptorRangeType.UnorderedAccessView, 1, 0));
        var description = new VersionedRootSignatureDescription(new RootSignatureDescription1(RootSignatureFlags.None, [new RootParameter1(table, ShaderVisibility.All)]));
        string? error = D3D12.D3D12SerializeVersionedRootSignature(description, out var blob);
        Assert.True(string.IsNullOrEmpty(error), error);
        Guid iid = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
        nint root = 0;

        using (blob)
        {
            byte[] bytes = blob!.AsBytes();

            fixed (byte* data = bytes)
            {
                var create = (delegate* unmanaged<nint, uint, byte*, nuint, Guid*, nint*, int>)XboxDevice.Vtable(device.Device)[CreateRootSignatureSlot];
                Assert.Equal(0, create(device.Device, 0, data, (nuint)bytes.Length, &iid, &root));
            }
        }

        return root;
    }

    private static uint* Map(nint resource)
    {
        void* data = null;
        Assert.Equal(0, ((delegate* unmanaged<nint, uint, void*, void**, int>)XboxDevice.Vtable(resource)[MapSlot])(resource, 0, null, &data));

        return (uint*)data;
    }
}
