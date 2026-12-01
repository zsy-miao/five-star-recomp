// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.States;

/// <summary>
/// What the game does with the textures it only reads (no render-target, depth-stencil or unordered-access flag: the
/// ones filled from memory) that it holds a resource for: the home states they are made in, the barriers that name
/// them by the state they ask for, and the copies that name them. Counted for the sample line: these are the uses that
/// would need a rule if such textures rested in COMMON, as uploads on a copy queue need (docs/gpu-resources.md).
/// </summary>
internal static class ReadOnlyTextureUses
{
    private const int Reads = ResourceStates.NonPixelShaderResource | ResourceStates.PixelShaderResource | ResourceStates.CopySource;

    private static long _made;
    private static long _madeCommon;
    private static long _madeRead;
    private static long _barriers;
    private static long _toRead;
    private static long _toCopyDest;
    private static long _toCommon;
    private static long _changed;
    private static long _copiesInto;
    private static long _copiesFrom;

    /// <summary>The sample line's fragment.</summary>
    public static string Summary
    {
        get
        {
            long barriers = Interlocked.Read(ref _barriers);
            long read = Interlocked.Read(ref _toRead);
            long copyDest = Interlocked.Read(ref _toCopyDest);
            long common = Interlocked.Read(ref _toCommon);
            string made = $"{Interlocked.Read(ref _made)} placed ({Interlocked.Read(ref _madeRead)} at home in a read state, {Interlocked.Read(ref _madeCommon)} in COMMON)";
            string named = $"{barriers} barriers named one ({read} to a read state, {copyDest} to COPY_DEST, {common} to COMMON, {barriers - read - copyDest - common} other; {Interlocked.Read(ref _changed)} changed its state)";

            return $"read-only textures: {made}, {named}, {Interlocked.Read(ref _copiesInto)} copies into one, {Interlocked.Read(ref _copiesFrom)} from one";
        }
    }

    /// <summary>The game placed a texture (slot 133) resting in <paramref name="home"/>; counted when it is <paramref name="readOnly"/>.</summary>
    public static void Made(bool readOnly, int home)
    {
        if (!readOnly)
        {
            return;
        }

        Interlocked.Increment(ref _made);

        if (home == ResourceStates.Common)
        {
            Interlocked.Increment(ref _madeCommon);
        }
        else if ((home & ~Reads) == 0)
        {
            Interlocked.Increment(ref _madeRead);
        }
    }

    /// <summary>A barrier of the game moves a read-only texture in state <paramref name="current"/> on its list to <paramref name="after"/>.</summary>
    [HotPath]
    public static void Barrier(int current, int after)
    {
        Interlocked.Increment(ref _barriers);

        if (current != after)
        {
            Interlocked.Increment(ref _changed);
        }

        if (after == ResourceStates.Common)
        {
            Interlocked.Increment(ref _toCommon);
        }
        else if ((after & ResourceStates.CopyDest) != 0)
        {
            Interlocked.Increment(ref _toCopyDest);
        }
        else if ((after & ~Reads) == 0)
        {
            Interlocked.Increment(ref _toRead);
        }
    }

    /// <summary>A copy of the game names a read-only texture, as its destination (<paramref name="into"/>) or its source.</summary>
    [HotPath]
    public static void Copy(bool into)
    {
        if (into)
        {
            Interlocked.Increment(ref _copiesInto);

            return;
        }

        Interlocked.Increment(ref _copiesFrom);
    }
}
