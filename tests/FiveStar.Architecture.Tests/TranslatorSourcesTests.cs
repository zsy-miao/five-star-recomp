// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;
using System.Xml.Linq;
using FiveStar.Architecture.Tests.Checking;
using Xunit;

namespace FiveStar.Architecture.Tests;

/// <summary>
/// The translation cache and the loader's program cache are keyed by the hash of FiveStar.Shaders' sources but Dxil/,
/// Cache/ and Bvh/ (the TranslatorSources target in its project file), and the backend's identity by the sources but
/// Translation/ and Bvh/ (CompilerSources), which is sound only while no translation or compile reaches those folders:
/// no other source names their namespaces, but the files that compile with the DXIL backend.
/// </summary>
public sealed partial class TranslatorSourcesTests
{
    private const string Project = "src/FiveStar.Shaders/";

    private const string Builder = "Bvh/";

    // The part of the translator the compile side uses, which CompilerSources takes as well.
    private const string CompilerPart = @"Translation\RuntimeIncludes.cs;@(EmbeddedResource)";

    private static readonly string[] Excluded = ["Dxil/", "Cache/", Builder];

    // What both hashes take besides the files, and the two hashes' input items (FiveStar.Shaders.csproj).
    private static readonly string[] BuildInputs = ["constants", "framework", "language", "sdk"];

    private static readonly string[] HashInputs = ["_TranslatorInput", "_CompilerInput"];

    // They compile HLSL with the backend (LlvmPostPass runs over the backend's output, --dxil-llvm-opt); translations
    // never call them.
    private static readonly string[] BackendFiles = ["Compilation/DxilBackendCompiler.cs", "Compilation/InProcessBackend.cs", "Compilation/LlvmPostPass.cs"];

    [Fact]
    public void No_source_in_the_translator_hash_reaches_the_dxil_backend_the_cache_readers_or_the_structure_builder()
    {
        var root = CodeBaseLoader.FindRoot(AppContext.BaseDirectory);
        var folder = Path.Combine(root, Project);
        var reaching = new List<string>();

        foreach (var path in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');

            if (relative.StartsWith("obj/", StringComparison.Ordinal) || relative.StartsWith("bin/", StringComparison.Ordinal)
                || Excluded.Any(excluded => relative.StartsWith(excluded, StringComparison.Ordinal)) || BackendFiles.Contains(relative))
            {
                continue;
            }

            reaching.AddRange(ReachingPattern().Matches(File.ReadAllText(path)).Select(match => $"{relative}: {match.Value}"));
        }

        Assert.True(reaching.Count == 0, "move them out of the hash's exclusions (FiveStar.Shaders.csproj):\n" + string.Join('\n', reaching));
    }

    /// <summary>
    /// The structure builder (Bvh/) is in neither hash, so nothing else in the assembly may name it: not the translator,
    /// not the DXIL backend, not the cache readers.
    /// </summary>
    [Fact]
    public void No_source_outside_the_structure_builder_names_it()
    {
        var folder = Path.Combine(CodeBaseLoader.FindRoot(AppContext.BaseDirectory), Project);
        var naming = new List<string>();

        foreach (var path in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');

            if (!relative.StartsWith("obj/", StringComparison.Ordinal) && !relative.StartsWith("bin/", StringComparison.Ordinal) && !relative.StartsWith(Builder, StringComparison.Ordinal))
            {
                naming.AddRange(BuilderPattern().Matches(File.ReadAllText(path)).Select(match => $"{relative}: {match.Value}"));
            }
        }

        Assert.True(naming.Count == 0, "the program cache identity leaves Bvh/ out (FiveStar.Shaders.csproj):\n" + string.Join('\n', naming));
    }

    /// <summary>
    /// The two hashes the program cache identity takes cover every source of the assembly but the structure builder:
    /// the translator hash leaves out exactly the folders the test above checks, the compiler hash the translator and the
    /// builder; both take the build inputs (constants, SDK, framework, language version); the runtime headers are in the
    /// translator hash; and the assembly references no other project or package whose code a hash would miss.
    /// </summary>
    [Fact]
    public void The_identity_hashes_cover_every_source_but_the_structure_builder()
    {
        var project = XDocument.Load(Path.Combine(CodeBaseLoader.FindRoot(AppContext.BaseDirectory), Project, "FiveStar.Shaders.csproj"));
        var items = project.Descendants().Where(element => element.Attribute("Include") is not null).ToList();
        var translator = items.Single(element => element.Name.LocalName == "_TranslatorSource");
        var compiler = items.Single(element => element.Name.LocalName == "_CompilerSource" && element.Attribute("Exclude") is not null);
        string[] translatorExcluded = Folders(translator);
        string[] compilerExcluded = Folders(compiler);

        Assert.Equal(Excluded.Order(StringComparer.Ordinal).ToArray(), translatorExcluded.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { Builder, "Translation/" }, compilerExcluded.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { Builder }, translatorExcluded.Intersect(compilerExcluded).ToArray());
        Assert.Contains("@(EmbeddedResource)", translator.Attribute("Include")!.Value, StringComparison.Ordinal);
        Assert.Contains(items, element => element.Name.LocalName == "_CompilerSource" && element.Attribute("Include")!.Value == CompilerPart);
        Assert.Equal(BuildInputs, items.Where(element => element.Name.LocalName == "_BuildInput").Select(element => element.Attribute("Include")!.Value.Split('=')[0]).Order(StringComparer.Ordinal).ToArray());

        Assert.All(HashInputs, name => Assert.Contains(items, element => element.Name.LocalName == name && element.Attribute("Include")!.Value == "@(_BuildInput)"));
        Assert.DoesNotContain(items, element => element.Name.LocalName is "ProjectReference" or "PackageReference" or "Reference" or "Analyzer");
    }

    /// <summary>
    /// The DXIL backend (Dxil/ and the files that run it) is keyed in the content store by CompilerSources, which leaves
    /// the translator out but RuntimeIncludes and the headers it reads: so the backend may use no other translator type,
    /// or a translator change could alter its output under an unchanged key. A backend file that imports the translator's
    /// namespace names none of its other types (a name the backend declares itself is the backend's), and none names a
    /// namespace below it or qualifies a type with it.
    /// </summary>
    [Fact]
    public void The_dxil_backend_uses_no_translator_type_but_the_runtime_includes()
    {
        var folder = Path.Combine(CodeBaseLoader.FindRoot(AppContext.BaseDirectory), Project);
        var backendFiles = Directory.EnumerateFiles(Path.Combine(folder, "Dxil"), "*.cs", SearchOption.AllDirectories).ToList();
        var own = backendFiles.Select(path => Path.GetFileNameWithoutExtension(path)).ToHashSet(StringComparer.Ordinal);
        var translator = Directory.EnumerateFiles(Path.Combine(folder, "Translation"), "*.cs").Select(path => Path.GetFileNameWithoutExtension(path)).Where(name => name != "RuntimeIncludes" && !own.Contains(name)).ToHashSet(StringComparer.Ordinal);
        var found = new List<string>();

        foreach (var path in backendFiles.Concat(BackendFiles.Select(file => Path.Combine(folder, file))))
        {
            var text = File.ReadAllText(path);
            var code = string.Join('\n', text.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            var relative = Path.GetRelativePath(folder, path);

            if (text.Contains("using FiveStar.Shaders.Translation;", StringComparison.Ordinal))
            {
                found.AddRange(WordPattern().Matches(code).Select(match => match.Value).Where(translator.Contains).Distinct().Select(name => $"{relative}: {name}"));
            }

            found.AddRange(QualifiedTranslatorPattern().Matches(code).Select(match => $"{relative}: {match.Value}"));
        }

        Assert.True(found.Count == 0, "the content-store key misses these translator types (CompilerSources, FiveStar.Shaders.csproj):\n" + string.Join('\n', found));
    }

    [GeneratedRegex(@"\b[A-Z]\w+\b")]
    private static partial Regex WordPattern();

    // A namespace below the translator's own (Translation.Emitters, .Core, ...) or a type qualified with it.
    [GeneratedRegex(@"FiveStar\.Shaders\.Translation\.\w+|(?<![\w.])Translation\.[A-Z]\w*")]
    private static partial Regex QualifiedTranslatorPattern();
    /// <summary>An item's excluded folders as "Name/".</summary>
    private static string[] Folders(XElement item)
    {
        return item.Attribute("Exclude")!.Value.Split(';').Select(pattern => pattern.Replace("\\**", "/", StringComparison.Ordinal)).ToArray();
    }

    [GeneratedRegex(@"FiveStar\.Shaders\.Bvh\b|(?<![\w.])Bvh\.[A-Z]\w*")]
    private static partial Regex BuilderPattern();

    // The namespaces, or a name qualified from inside FiveStar.Shaders (Dxil.Ir.X, Cache.ProgramIndex, Bvh.XdxrBlas).
    [GeneratedRegex(@"FiveStar\.Shaders\.(?:Dxil|Cache|Bvh)\b|(?<![\w.])(?:Dxil|Cache|Bvh)\.[A-Z]\w*")]
    private static partial Regex ReachingPattern();
}
