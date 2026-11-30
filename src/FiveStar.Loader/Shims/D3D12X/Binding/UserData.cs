// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// Root arguments to user SGPRs. The console packs root parameters into user SGPRs from s8 (vertex, pixel and mesh
/// programs) or s4 (compute) (docs/pipeline-cache.md, Bindings); a translated program reads SGPR n as
/// <c>user_sgpr(n)</c>, dword n of <c>cbuffer UserData</c>, except mesh and geometry programs, which read
/// <c>user_sgpr(n - 8)</c>. One CBV serves both stages of a pipeline, so graphics SGPRs 8 to 15 are also written to
/// dwords 0 to 7, which no program reads as its own (s0 to s7 never hold a root parameter).
/// </summary>
internal static unsafe class UserData
{
    public const uint GraphicsBase = 8;
    public const uint ComputeBase = 4;

    /// <summary>The dwords a graphics stage's SGPRs span (s0 to s31) and a compute program's (s0 to s15): what every upload holds at least.</summary>
    public const uint GraphicsDwords = GraphicsBase + RootLayouts.GraphicsSgprs;
    public const uint ComputeDwords = ComputeBase + RootLayouts.ComputeSgprs;

    /// <summary>System SGPRs before the user data of merged (mesh, geometry) programs.</summary>
    private const uint MergedShift = 8;

    /// <summary>Dropped writes logged in full; the rest are only counted.</summary>
    private const long DropsLogged = 16;

    private static readonly long[] Drops = new long[(int)UserDataDrop.PastUserData + 1];

    /// <summary>Root arguments dropped because they had no SGPR to go to, over all reasons: 0 for a game that sets a root signature first.</summary>
    public static long Dropped => DroppedFor(UserDataDrop.NoLayout) + DroppedFor(UserDataDrop.NoParameter) + DroppedFor(UserDataDrop.NoDword) + DroppedFor(UserDataDrop.PastUserData);

    /// <summary>"N root arguments dropped (...)" for the sample line and the stability report.</summary>
    public static string Summary => $"{Dropped} root arguments dropped (no root signature layout {DroppedFor(UserDataDrop.NoLayout)}, no such parameter {DroppedFor(UserDataDrop.NoParameter)}, no such dword {DroppedFor(UserDataDrop.NoDword)}, past the user data {DroppedFor(UserDataDrop.PastUserData)})";

    /// <summary>Root arguments dropped for <paramref name="reason"/>.</summary>
    public static long DroppedFor(UserDataDrop reason)
    {
        return Interlocked.Read(ref Drops[(int)reason]);
    }

    /// <summary>Dwords per 16 bytes, the unit of the upload.</summary>
    private const uint DwordsPerVector = 4;

    /// <summary>Bits of the low dword of an address.</summary>
    private const int HighShift = 32;

    /// <summary>
    /// Writes dword <paramref name="dword"/> of root parameter <paramref name="parameter"/>. A write that has no place
    /// (no root signature with a known layout on the bind point, no such parameter, no such dword of it, or an SGPR
    /// past the user data) is dropped and counted (<see cref="Dropped"/>): the program then reads what the SGPR held.
    /// </summary>
    [HotPath]
    public static void Write(CommandListBindings* bindings, bool compute, uint parameter, uint dword, uint value)
    {
        RootLayout* layout = compute ? bindings->ComputeLayout : bindings->GraphicsLayout;

        if (layout == null || parameter >= (uint)layout->Count || dword >= layout->Sizes[parameter])
        {
            Drop(Missing(layout, parameter), compute, parameter, dword);

            return;
        }

        uint first = GraphicsBase;

        if (compute)
        {
            first = ComputeBase;
        }

        if (first + layout->Offsets[parameter] + dword >= CommandListBindings.UserDataDwords)
        {
            Drop(UserDataDrop.PastUserData, compute, parameter, dword);

            return;
        }

        // A value the SGPR already holds leaves the bind point clean: the game sets the same arguments again between
        // draws, and each dirty draw uploads the user data and binds it anew.
        if (compute)
        {
            if (WriteSgpr(bindings->Compute, ComputeBase + layout->Offsets[parameter] + dword, value))
            {
                bindings->ComputeDirty = 1;
            }

            return;
        }

        uint sgpr = GraphicsBase + layout->Offsets[parameter] + dword;
        bool changed = WriteSgpr(bindings->Graphics, sgpr, value);

        if (sgpr < GraphicsBase + MergedShift)
        {
            changed |= WriteSgpr(bindings->Graphics, sgpr - MergedShift, value);
        }

        if (changed)
        {
            bindings->GraphicsDirty = 1;
        }
    }

    /// <summary>
    /// The user-data dwords a draw or dispatch must upload: up to the last SGPR of the bind point's root signature (the
    /// graphics base covers dwords 0 to 7, the copy mesh programs read), rounded up to 16 bytes, and never fewer than the
    /// stage's user SGPRs (<see cref="GraphicsDwords"/>, <see cref="ComputeDwords"/>); all 128 without a known layout.
    /// A program reads SGPRs its root signature has no parameter for: PS_DeferredPedTexturedNC takes its texture table
    /// from s15 and its sampler table from s16 where the root signature ends at s14 (7 SGPRs, 16 dwords uploaded).
    /// Past the upload such an SGPR read what the ring block held from the recording that had it before: s16 was not 0
    /// in one draw in ten, and that draw sampled with other samplers.
    /// </summary>
    [HotPath]
    public static uint Used(CommandListBindings* bindings, bool compute)
    {
        RootLayout* layout = compute ? bindings->ComputeLayout : bindings->GraphicsLayout;

        if (layout == null)
        {
            return CommandListBindings.UserDataDwords;
        }

        uint used = GraphicsBase;
        uint least = GraphicsDwords;

        if (compute)
        {
            used = ComputeBase;
            least = ComputeDwords;
        }

        used = (used + (uint)layout->Sgprs() + DwordsPerVector - 1) & ~(DwordsPerVector - 1);

        if (used < least)
        {
            used = least;
        }

        if (used > CommandListBindings.UserDataDwords)
        {
            used = CommandListBindings.UserDataDwords;
        }

        return used;
    }

    /// <summary>
    /// A bind point takes another root signature: its SGPRs read zero until the game sets their arguments again. Left as
    /// they were, a parameter the game did not set again kept what the last root signature's parameter at that SGPR held
    /// (a table pointer read as a constant, half of a root address).
    /// </summary>
    [HotPath]
    public static void Forget(CommandListBindings* bindings, bool compute)
    {
        uint* data = compute ? bindings->Compute : bindings->Graphics;
        new Span<uint>(data, CommandListBindings.UserDataDwords).Clear();
    }

    /// <summary>What a write lacks that found no dword of a parameter.</summary>
    private static UserDataDrop Missing(RootLayout* layout, uint parameter)
    {
        if (layout == null)
        {
            return UserDataDrop.NoLayout;
        }

        if (parameter >= (uint)layout->Count)
        {
            return UserDataDrop.NoParameter;
        }

        return UserDataDrop.NoDword;
    }

    /// <summary>Counts a dropped write and logs the first few.</summary>
    private static void Drop(UserDataDrop reason, bool compute, uint parameter, uint dword)
    {
        Interlocked.Increment(ref Drops[(int)reason]);

        if (Dropped <= DropsLogged)
        {
            string point = compute ? "compute" : "graphics";
            ShimContext.ActiveRuntime?.Log.Warn($"[d3d12_xs] root argument dropped ({reason}): {point} parameter {parameter}, dword {dword}, thread {Environment.CurrentManagedThreadId}");
        }
    }

    /// <summary>Writes a 64-bit address to the two SGPRs of a root descriptor.</summary>
    [HotPath]
    public static void WriteAddress(CommandListBindings* bindings, bool compute, uint parameter, ulong address)
    {
        Write(bindings, compute, parameter, 0, (uint)address);
        Write(bindings, compute, parameter, 1, (uint)(address >> HighShift));
    }

    /// <summary>Writes the SGPR; whether its value changed.</summary>
    [HotPath]
    private static bool WriteSgpr(uint* data, uint sgpr, uint value)
    {
        if (sgpr >= CommandListBindings.UserDataDwords || data[sgpr] == value)
        {
            return false;
        }

        data[sgpr] = value;

        return true;
    }
}
