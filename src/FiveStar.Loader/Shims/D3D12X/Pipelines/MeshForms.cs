// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Pipelines;

/// <summary>
/// Which form of a mesh program runs: the producer keeps a line beside its DXIL (<c>&lt;name&gt;.meshform</c>) when it
/// makes it, and the first load of the program logs it once (<c>[d3d12_xs] mesh form</c>): native, with its wave floor
/// and wave exchanges, or the superstep form. A program made without the line (an older build) is named so.
/// </summary>
internal static class MeshForms
{
    public const string Extension = ".meshform";

    private const int HeaderLines = 3;
    private const string Comment = "// ";

    /// <summary>The line for a mesh program's form: <paramref name="superstep"/> for the wave32 variant, else native.</summary>
    public static string Describe(bool superstep, string hlsl)
    {
        var heads = hlsl.Split('\n').Take(HeaderLines).Where(line => line.StartsWith(Comment, StringComparison.Ordinal)).Select(line => line[Comment.Length..].Trim());
        var facts = string.Join("; ", heads.Where(line => line.StartsWith("program wave", StringComparison.Ordinal) || line.StartsWith("wave exchanges", StringComparison.Ordinal)));

        if (superstep && hlsl.StartsWith(FiveStar.Shaders.Translation.TranslationOptions.PairedLanesComment, StringComparison.Ordinal))
        {
            return $"paired lanes (wave32 variant); {facts}";
        }

        if (superstep)
        {
            return $"superstep (wave32 variant); {facts}";
        }

        return $"native; {facts}";
    }

    /// <summary>Logs the form of the mesh program at <paramref name="dxil"/> once, when its line sits beside it.</summary>
    public static void Note(string name, string dxil)
    {
        var path = Path.ChangeExtension(dxil, Extension);

        if (!File.Exists(path))
        {
            return;
        }

        var text = File.ReadAllText(path).Trim();
        var message = $"[d3d12_xs] mesh form {name}: {text}";
        var runtime = ShimContext.ActiveRuntime;

        if (runtime is null)
        {
            ShimContext.Log?.Info($"  {message}");

            return;
        }

        runtime.D3D12X.Warnings.Warn($"mesh-form-{name}", message);
    }
}
