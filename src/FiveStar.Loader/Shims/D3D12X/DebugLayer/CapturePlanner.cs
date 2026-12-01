// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.D3D12X.Binding;
using FiveStar.Shaders.Translation;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// Finds what a captured dispatch reaches (<see cref="DispatchCaptures"/>), on the game's thread as it records it: the
/// tables its programs read (<see cref="TableReaches"/> by SGPR, and every table the root signature declares, as far as
/// a bind mirrors it), their window bytes, the game memory each V# with a console base names, the views each record's
/// desktop index names (<see cref="ViewLiveness"/>'s notes, a texture whole), and the memory of each root CBV, SRV
/// and UAV (whose size the root does not say).
/// </summary>
internal static unsafe class CapturePlanner
{
    /// <summary>A record's dwords: base low, base high with the V# stride, num_records, the dword with the type.</summary>
    private const int BaseHighDword = 1;
    private const int RecordsDword = 2;
    private const int TypeDword = 3;

    /// <summary>SQ_RSRC_IMG_* types start at 8 in dword 3 bits 28-31; below is a V# (SQ_RSRC_BUF).</summary>
    private const int TypeShift = 28;
    private const uint FirstImageType = 8;
    private const uint HighMask = 0xFFFF;
    private const int StrideShift = 16;
    private const uint StrideMask = 0x3FFF;
    private const int HighShift = 32;

    /// <summary>Bytes read at a root CBV (D3D12_REQ_CONSTANT_BUFFER_ELEMENT_COUNT 4096 x 16) and at a root SRV or UAV.</summary>
    private const ulong RootConstantBufferBytes = 1 << 16;
    private const ulong RootViewBytes = 1 << 20;

    /// <summary>Bytes kept of one V#'s range.</summary>
    private const ulong MaxRangeBytes = 64UL << 20;

    /// <summary>A buffer up to this size is searched for the V#s it holds (<see cref="Pointed"/>), pair of dwords by pair.</summary>
    private const ulong PointerBufferBytes = 1 << 16;
    private const int PointerDwords = 2;

    /// <summary>ID3D12Device::GetDescriptorHandleIncrementSize and D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV (d3d12.h).</summary>
    private const int IncrementSlot = 15;
    private const int ViewHeapType = 0;

    /// <summary>A mesh program's SGPR n is user-data dword n - 8 (merged programs' system SGPRs come first).</summary>
    private const int MeshShift = 8;
    private const string NameSeparator = " + ";

    /// <summary>
    /// What a capture reaches from the user data of <paramref name="list"/>'s compute bind point, or with
    /// <paramref name="graphics"/> its graphics bind point (a mesh draw).
    /// </summary>
    public static CapturePlan Plan(XboxObject* list, string pipeline, bool graphics = false)
    {
        var d3d12x = ShimContext.Runtime.D3D12X;
        var window = d3d12x.Bindings.Window;
        var bindings = CommandListBindings.Of(list);
        uint* dwords = bindings->Compute;
        var layout = bindings->ComputeLayout;
        uint first = UserData.ComputeBase;

        if (graphics)
        {
            dwords = bindings->Graphics;
            layout = bindings->GraphicsLayout;
            first = UserData.GraphicsBase;
        }

        var userData = new ReadOnlySpan<uint>(dwords, CommandListBindings.UserDataDwords).ToArray();
        var plan = new CapturePlan(pipeline, userData, UserDataConstants.Enabled, window.Bytes) { Mesh = graphics };

        if (window.Data == null || window.ViewHeap == 0)
        {
            plan.Notes.Add("no descriptor window yet: no table was captured");

            return plan;
        }

        nint device = d3d12x.Objects.DesktopDevice;
        uint increment = ((delegate* unmanaged<nint, int, uint>)ComObject.Slot(device, IncrementSlot))(device, ViewHeapType);
        var heap = (DesktopCalls.HeapCpuStart(window.ViewHeap), increment);

        foreach (var (pointer, records) in Tables(plan, layout, first, graphics))
        {
            Table(list, plan, window, heap, pointer, records);
        }

        RootViews(plan, layout, first);

        return plan;
    }

    /// <summary>
    /// The tables by window offset, with the records read past each: the programs' reach and the root's tables. For a
    /// mesh draw only the mesh program's reach: its SGPR n reads user-data dword n - 8 (<see cref="UserData"/>), and the
    /// root's tables, which the pixel program shares, are left out (they held most of a draw's textures: a capture of
    /// 3 GiB stalled the game into its watchdog).
    /// </summary>
    private static Dictionary<uint, uint> Tables(CapturePlan plan, RootLayout* layout, uint first, bool mesh)
    {
        var tables = new Dictionary<uint, uint>();
        var names = plan.Pipeline;
        int shift = 0;

        if (mesh)
        {
            names = plan.Pipeline.Split(NameSeparator)[^1];
            shift = MeshShift;
        }

        foreach (var entry in TableReaches.OfNames(names))
        {
            int dword = entry.Sgpr - shift;

            if (entry.Sgpr >= 0 && dword >= 0 && dword < plan.UserData.Length)
            {
                AddTable(tables, plan.UserData[dword], entry.Records);
            }
        }

        if (mesh)
        {
            return tables;
        }

        for (uint parameter = 0; layout != null && parameter < (uint)layout->Count; parameter++)
        {
            uint sgpr = first + layout->Offsets[parameter];

            if (layout->Kind(parameter) == RootParameterKind.Table && sgpr < plan.UserData.Length)
            {
                AddTable(tables, plan.UserData[sgpr], DescriptorWindow.MirroredRecords(layout->Extents[parameter]));
            }
        }

        return tables;
    }

    private static void AddTable(Dictionary<uint, uint> tables, uint pointer, uint records)
    {
        if (pointer % DescriptorWindow.ViewRecordBytes != 0)
        {
            return;
        }

        records = Math.Min(records, DescriptorWindow.MaxTableRecords);
        tables[pointer] = Math.Max(records, tables.GetValueOrDefault(pointer));
    }

    /// <summary>A table's window bytes, then for a view table what each of its records names.</summary>
    private static void Table(XboxObject* list, CapturePlan plan, DescriptorWindow window, (nint Start, uint Increment) heap, uint pointer, uint records)
    {
        ulong end = Math.Min((ulong)pointer + ((ulong)records * DescriptorWindow.ViewRecordBytes), window.Bytes);

        if (pointer >= end)
        {
            return;
        }

        plan.Patches.Add((pointer, new ReadOnlySpan<byte>(window.Data + pointer, (int)(end - pointer)).ToArray()));

        for (ulong offset = pointer; offset < end && offset < DescriptorWindow.NullTableBase; offset += DescriptorWindow.ViewRecordBytes)
        {
            Record(list, plan, heap, (uint*)(window.Data + offset), pointer != 0);
        }
    }

    /// <summary>A V# with a console base: its range of game memory; any other record: the view its desktop index names.</summary>
    private static void Record(XboxObject* list, CapturePlan plan, (nint Start, uint Increment) heap, uint* record, bool own)
    {
        uint high = record[BaseHighDword] & HighMask;
        bool buffer = record[TypeDword] >> TypeShift < FirstImageType;

        if (buffer && high != 0)
        {
            ulong stride = (record[BaseHighDword] >> StrideShift) & StrideMask;
            ulong bytes = record[RecordsDword] * Math.Max(stride, 1);
            ulong address = record[0] | ((ulong)high << HighShift);

            if (bytes != 0)
            {
                Named(plan, address, Math.Min(bytes, MaxRangeBytes), own);
                Pointed(plan, address, bytes);
            }

            return;
        }

        uint index = record[DescriptorWindow.MirroredDesktopDword];

        // A mesh draw's table 0 is an SGPR that holds no table: its records named some 500 textures of other draws,
        // which took the cap from the game memory the program reads.
        if (!own && plan.Mesh)
        {
            return;
        }

        if (index >= DescriptorWindow.ReservedViews && index < DescriptorWindow.MaxViews && plan.SeenIndices.Add(index))
        {
            CaptureViews.View(list, plan, index, heap.Start + (nint)((ulong)index * heap.Increment));
        }
    }

    /// <summary>
    /// Each root CBV, SRV and UAV of the bind point's root: a range at its address; and each pair of root constants that
    /// holds a mapped console address (a pointer the game passes as constants).
    /// </summary>
    private static void RootViews(CapturePlan plan, RootLayout* layout, uint first)
    {
        for (uint parameter = 0; layout != null && parameter < (uint)layout->Count; parameter++)
        {
            var kind = layout->Kind(parameter);
            uint sgpr = first + layout->Offsets[parameter];

            if (kind == RootParameterKind.Constants)
            {
                ConstantPointers(plan, sgpr, layout->Sizes[parameter]);

                continue;
            }

            if (kind is not (RootParameterKind.ConstantBuffer or RootParameterKind.ShaderResource or RootParameterKind.UnorderedAccess) || sgpr + 1 >= plan.UserData.Length)
            {
                continue;
            }

            ulong address = plan.UserData[sgpr] | ((ulong)plan.UserData[sgpr + 1] << HighShift);
            ulong bytes = kind == RootParameterKind.ConstantBuffer ? RootConstantBufferBytes : RootViewBytes;
            AddMemory(plan, address, bytes);
        }
    }

    /// <summary>Consecutive constants (low, high) whose address the address map has a page for: <see cref="RootViewBytes"/> there.</summary>
    private static void ConstantPointers(CapturePlan plan, uint first, uint count)
    {
        var views = ShimContext.Runtime.D3D12X.MemoryViews;

        for (uint sgpr = first; sgpr + 1 < first + count && sgpr + 1 < plan.UserData.Length; sgpr++)
        {
            uint high = plan.UserData[sgpr + 1];
            ulong address = plan.UserData[sgpr] | ((ulong)high << HighShift);

            if (high != 0 && high < AddressMap.Spans && views.Maps(address, 1))
            {
                AddMemory(plan, address, RootViewBytes);
            }
        }
    }

    /// <summary>
    /// The V#s a small buffer of game memory holds: a program loads a view's base from such a buffer and reads through
    /// it (the skinning programs take their vertex buffers so), which left those ranges zeros in a replay. Every pair
    /// of dwords that is a console address the address map has a page for adds its range: the records after it times
    /// its stride when the dwords read as a V#, else <see cref="RootViewBytes"/>. One level only.
    /// </summary>
    private static void Pointed(CapturePlan plan, ulong address, ulong bytes)
    {
        if (bytes > PointerBufferBytes)
        {
            return;
        }

        uint[] dwords = new uint[bytes / sizeof(uint)];
        nint cpu = ShimContext.Runtime.XMemPhysical.CpuAddress((nint)address);

        fixed (uint* data = dwords)
        {
            if (dwords.Length == 0 || !Memory.GuardedRead.TryCopy(cpu, data, (nuint)dwords.Length * sizeof(uint)))
            {
                return;
            }
        }

        var views = ShimContext.Runtime.D3D12X.MemoryViews;

        for (int at = 0; at + PointerDwords <= dwords.Length; at += PointerDwords)
        {
            uint high = dwords[at + BaseHighDword] & HighMask;
            ulong target = dwords[at] | ((ulong)high << HighShift);

            if (high != 0 && high < AddressMap.Spans && views.Maps(target, 1))
            {
                plan.Pointed.Add((target, PointedBytes(dwords, at)));
            }
        }
    }

    /// <summary>The bytes behind a pointer found at <paramref name="at"/>: a V#'s records times its stride, capped, when two more dwords follow.</summary>
    private static ulong PointedBytes(uint[] dwords, int at)
    {
        if (at + TypeDword >= dwords.Length || dwords[at + TypeDword] >> TypeShift >= FirstImageType)
        {
            return RootViewBytes;
        }

        ulong stride = (dwords[at + BaseHighDword] >> StrideShift) & StrideMask;
        ulong bytes = dwords[at + RecordsDword] * Math.Max(stride, 1);

        if (bytes == 0)
        {
            return RootViewBytes;
        }

        return Math.Min(bytes, MaxRangeBytes);
    }

    /// <summary>
    /// A range a table record names. The table at window offset 0 (an SGPR that holds no table reads as one: 1,024
    /// records naming some 230 MiB the program does not view by a constant offset) ranks with the ranges found through
    /// buffers, behind the program's own tables: it took the room of a skinning dispatch's output buffers.
    /// </summary>
    private static void Named(CapturePlan plan, ulong address, ulong bytes, bool own)
    {
        if (own)
        {
            AddMemory(plan, address, bytes);
        }
        else if (address != 0)
        {
            plan.Pointed.Add((address, bytes));
        }
    }

    private static void AddMemory(CapturePlan plan, ulong address, ulong bytes)
    {
        if (address != 0)
        {
            plan.Memory.Add((address, bytes));
        }
    }
}
