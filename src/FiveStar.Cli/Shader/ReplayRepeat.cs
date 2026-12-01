// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using FiveStar.Graphics;
using FiveStar.Graphics.Replay;

namespace FiveStar.Cli.Shader;

/// <summary>
/// <c>--repeat N</c>: the capture replayed N times on fresh bindings, each run's outputs compared with the first run's
/// over their data, not a texture row's padding (a program that writes other words on the same inputs races or reads
/// something unset), and after each run the
/// window guard's cap table as the program left it: per program that ran into a cap, its id and the threads past the
/// block cap, groups past the round bound and waves past the loop cap (rdna_prelude ss_cap_hit). The table's offset
/// is the <c>FIVESTAR_CAP_TABLE</c> define of the program's header.
/// </summary>
internal static partial class ReplayRepeat
{
    private const string WindowId = "window";
    private const int Slots = 1024;
    private const int SlotBytes = 16;
    private const int BlockDword = 1;
    private const int RoundDword = 2;
    private const int LoopDword = 3;

    /// <summary>Runs the repeats and prints a line per run; true when every run wrote what the first did.</summary>
    public static bool Run(GpuDevice device, CaptureFolder folder, DispatchCapture capture, ReplayCandidate candidate, int repeat, bool importGameMemory)
    {
        var table = TableOffset(capture.Program.Header);
        var watched = capture with { Resources = [.. capture.Resources.Select(Watched)] };
        var replay = new DispatchReplay(device.Device) { ImportGameMemory = importGameMemory };
        var resources = capture.Resources.ToDictionary(resource => resource.Id, StringComparer.Ordinal);
        IReadOnlyDictionary<string, byte[]>? first = null;
        var same = true;

        Console.WriteLine($"{capture.Program.Name} on {device.AdapterName}: {candidate.Source}, {repeat} replays on fresh bindings");

        for (var run = 1; run <= repeat; run++)
        {
            var outputs = replay.Run(folder, watched, candidate.Dxil, 1).Outputs;
            var differing = new List<string>();

            if (first is null)
            {
                first = outputs;
            }
            else
            {
                differing = [.. outputs.Where(output => output.Key != WindowId && Differs(resources[output.Key], first[output.Key], output.Value)).Select(output => output.Key)];
            }

            same &= differing.Count == 0;
            var verdict = differing.Count == 0 ? "outputs as run 1" : "outputs differ from run 1: " + string.Join(", ", differing);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  run {run}: {verdict}; caps: {Caps(outputs.GetValueOrDefault(WindowId), table)}"));
        }

        return same;
    }

    /// <summary>
    /// Whether two runs wrote different data: a texture's rows only, as the comparison with a capture does (a row's
    /// padding in a readback buffer is whatever the buffer held, which made 3D textures look different from run to run).
    /// </summary>
    private static bool Differs(CapturedResource resource, byte[] first, byte[] output)
    {
        return OutputComparison.Compare(resource, first, output, null, 0).Differing != 0;
    }

    /// <summary>The cap table's byte offset in the window from the program's defines; null when the program has none.</summary>
    private static int? TableOffset(string? header)
    {
        var match = TablePattern().Match(header ?? string.Empty);

        if (!match.Success)
        {
            return null;
        }

        return int.Parse(match.Groups["offset"].Value, CultureInfo.InvariantCulture);
    }

    private static string Caps(byte[]? window, int? table)
    {
        if (window is null || table is null || table.Value + (Slots * SlotBytes) > window.Length)
        {
            return "no cap table";
        }

        var hits = new List<string>();

        for (var slot = 0; slot < Slots; slot++)
        {
            var entry = window.AsSpan(table.Value + (slot * SlotBytes), SlotBytes);
            uint blocks = Dword(entry, BlockDword);
            uint rounds = Dword(entry, RoundDword);
            uint loops = Dword(entry, LoopDword);

            if (blocks != 0 || rounds != 0 || loops != 0)
            {
                hits.Add(string.Create(CultureInfo.InvariantCulture, $"program 0x{Dword(entry, 0):x8}: {blocks} threads past the block cap, {rounds} groups past the round bound, {loops} waves past the loop cap"));
            }
        }

        if (hits.Count == 0)
        {
            return "none";
        }

        return string.Join("; ", hits);
    }

    /// <summary>The descriptor window is read back after each run (its cap table), with no captured reference.</summary>
    private static CapturedResource Watched(CapturedResource resource)
    {
        if (resource.Id != WindowId)
        {
            return resource;
        }

        return resource with { MeshOutput = true };
    }

    private static uint Dword(ReadOnlySpan<byte> bytes, int index)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes[(index * sizeof(uint))..]);
    }

    [GeneratedRegex(@"#define FIVESTAR_CAP_TABLE (?<offset>\d+)u")]
    private static partial Regex TablePattern();
}
