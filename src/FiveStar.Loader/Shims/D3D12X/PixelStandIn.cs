// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Shaders.Compilation;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// <c>--pixel-stand-in &lt;name part,...&gt;</c> (diagnostic): a graphics pipeline whose pixel program's name holds one
/// of the parts runs an empty pixel shader in its place (no inputs, no outputs: the targets keep what they held, depth
/// is still tested and written). Its pass in <c>--gpu-timings</c> then costs its vertex or mesh stage and the raster
/// work alone, so a pass's time splits between its stages. The picture of those draws is wrong by design.
/// </summary>
internal static class PixelStandIn
{
    private const string Source = "void main() {}\n";
    private const string Profile = "ps";

    private static string[] _parts = [];

    /// <summary>The name parts (<c>--pixel-stand-in</c>); empty for none.</summary>
    public static IReadOnlyList<string> Parts
    {
        get => _parts;
        set => _parts = [.. value];
    }

    /// <summary>The compiled empty pixel shader; null when none is wanted or it did not compile.</summary>
    public static byte[]? Code { get; private set; }

    private static long _used;

    /// <summary>Pipelines made with the stand-in.</summary>
    public static long Used => Interlocked.Read(ref _used);

    /// <summary>Compiles the stand-in with <paramref name="compiler"/> when parts are named; what came of it for the log.</summary>
    public static string Prepare(DxcLibraryCompiler compiler, string folder)
    {
        if (_parts.Length == 0)
        {
            return string.Empty;
        }

        var (dxil, messages) = compiler.CompileBytes(new CompileRequest(Path.Combine(folder, "pixel_stand_in.hlsl"), Source, Profile, DisableOptimizations: false));
        Code = dxil;

        if (dxil is null)
        {
            return $"; --pixel-stand-in: the empty pixel shader did not compile ({messages.Trim()})";
        }

        return $"; --pixel-stand-in: an empty pixel shader for pixel programs named {string.Join(", ", _parts)}";
    }

    /// <summary>The stand-in for the pixel program <paramref name="name"/>, or null when it keeps its own.</summary>
    public static byte[]? For(string name)
    {
        if (Code is null || !_parts.Any(part => name.Contains(part, StringComparison.Ordinal)))
        {
            return null;
        }

        Interlocked.Increment(ref _used);

        return Code;
    }
}
