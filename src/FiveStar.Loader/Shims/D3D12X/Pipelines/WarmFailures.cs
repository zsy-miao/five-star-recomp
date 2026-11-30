// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FiveStar.Loader.Native;

namespace FiveStar.Loader.Shims.D3D12X.Pipelines;

/// <summary>
/// The refusals a warm-up recorded (<see cref="PipelineWarmup.FailureFile"/>), one <c>key hresult @stamp @day names</c>
/// line each. A recorded refusal keeps a later warm-up from building the pipeline again only while it can still hold:
/// the same loader build, driver and root signature (the stamp), within <see cref="MaximumAge"/>, and not out of memory,
/// which depends on the machine's state at the time. Every other line, and every line with <c>--warm-retry-failures</c>,
/// is tried again (a run on an RTX 5090 skipped all 125 of its candidates for E_OUTOFMEMORY lines of earlier runs and
/// built none).
/// </summary>
internal static class WarmFailures
{
    /// <summary>How long a recorded refusal holds.</summary>
    public static readonly TimeSpan MaximumAge = TimeSpan.FromDays(7);

    private const string DayFormat = "yyyyMMdd";
    private const string TemporarySuffix = ".tmp";
    private const char Mark = '@';
    private const int StampBytes = 8;

    // A stamped line: key, HRESULT, @stamp, @day, then the names.
    private const int StampField = 2;
    private const int DayField = 3;
    private const int MarkedFields = 4;

    /// <summary>
    /// The stamp of this run: the loader build (its module version id, which every changed build has anew), whether heavy
    /// pipelines go through a host (<c>--host-pipelines</c>), the adapter's driver, and the root signature with the
    /// options that change it. The DXIL is in the key itself, so translation options need no place here.
    /// </summary>
    public static string Stamp()
    {
        var build = typeof(WarmFailures).Module.ModuleVersionId.ToString("N");
        var salt = PipelineLibraryCache.Salt(Binding.UserDataConstants.Enabled, MeshLaunch.Enabled) ?? [];
        string hosted = PipelineHost.Current is null ? "loader" : "host";

        return Stamp($"{build} {hosted}", CompileBudget.VendorId, CompileBudget.DriverVersion, salt);
    }

    /// <summary>The stamp of <paramref name="build"/> (and its flags), the adapter's vendor and driver, and a cache salt.</summary>
    public static string Stamp(string build, uint vendorId, long driverVersion, byte[] salt)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{build} {vendorId:x4} {driverVersion:x} {Convert.ToHexString(salt)}");

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, StampBytes));
    }

    /// <summary>The line recording <paramref name="key"/>'s refusal with <paramref name="hr"/> on <paramref name="day"/>.</summary>
    public static string Line(string key, int hr, string stamp, DateTime day, string names)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{key} {HResult.Format(hr)} {Mark}{stamp} {Mark}{day.ToString(DayFormat, CultureInfo.InvariantCulture)} {names}");
    }

    /// <summary>The keys of <paramref name="lines"/> whose refusal still holds for <paramref name="stamp"/> on <paramref name="today"/>.</summary>
    public static HashSet<string> Holding(IEnumerable<string> lines, string stamp, DateTime today)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            var parts = line.Split(' ');

            if (parts.Length >= MarkedFields && Holds(parts[1], parts[StampField], parts[DayField], stamp, today))
            {
                keys.Add(parts[0]);
            }
        }

        return keys;
    }

    /// <summary>The holding refusals of the file at <paramref name="path"/>; none when it is missing or <paramref name="retryAll"/>.</summary>
    public static HashSet<string> Read(string path, bool retryAll)
    {
        if (retryAll || !File.Exists(path))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return Holding(File.ReadLines(path), Stamp(), DateTime.UtcNow);
    }

    /// <summary>
    /// Drops the stamped lines of the file at <paramref name="path"/> that are past <see cref="MaximumAge"/> on
    /// <paramref name="today"/> and so hold for no run: every loader build records its refusals under its own stamp, and
    /// the file would grow with each. Lines without a stamp stay, as runs of older builds still read them. Returns the
    /// lines dropped; 0 when the file is missing or in use.
    /// </summary>
    public static int Prune(string path, DateTime today)
    {
        try
        {
            if (!File.Exists(path))
            {
                return 0;
            }

            var lines = File.ReadAllLines(path);
            var kept = lines.Where(line => !Expired(line, today)).ToArray();

            if (kept.Length != lines.Length)
            {
                File.WriteAllLines(path + TemporarySuffix, kept);
                File.Move(path + TemporarySuffix, path, overwrite: true);
            }

            return lines.Length - kept.Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static bool Holds(string hr, string stamp, string day, string current, DateTime today)
    {
        // Lines of runs before the stamp (key hresult names) carry no mark: tried again once, then recorded anew.
        if (stamp != $"{Mark}{current}" || hr == HResult.Format(HResult.OutOfMemory))
        {
            return false;
        }

        var recorded = Day(day);

        return recorded.HasValue && today - recorded.Value <= MaximumAge;
    }

    /// <summary>Whether a line carries a day past <see cref="MaximumAge"/>.</summary>
    private static bool Expired(string line, DateTime today)
    {
        var parts = line.Split(' ');

        if (parts.Length < MarkedFields)
        {
            return false;
        }

        var recorded = Day(parts[DayField]);

        return recorded.HasValue && today - recorded.Value > MaximumAge;
    }

    /// <summary>The day of a line's <c>@yyyyMMdd</c> field; null when it is none.</summary>
    private static DateTime? Day(string field)
    {
        if (!field.StartsWith(Mark) || !DateTime.TryParseExact(field[1..], DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var day))
        {
            return null;
        }

        return day;
    }
}
