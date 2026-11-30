// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Diagnostics;

/// <summary>
/// The parts of a diagnostics line, each from a provider of its own. A provider that throws (its counters are written
/// by the threads whose work it counts) is logged once by name and leaves a note in its place; the others still give
/// their part. A diagnostics thread must never end the game.
/// </summary>
internal sealed class GuardedSummaries
{
    private readonly object _gate = new();
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private readonly LoaderLog _log;

    public GuardedSummaries(LoaderLog log)
    {
        _log = log;
    }

    /// <summary>The text of <paramref name="provider"/> (empty for null), or "<paramref name="provider"/> failed" when it throws.</summary>
    public string Of(string provider, Func<string?> summary)
    {
        try
        {
            return summary() ?? string.Empty;
        }
        catch (Exception exception)
        {
            Report(provider, exception);

            return $"{provider} failed";
        }
    }

    /// <summary>As <see cref="Of"/>, for a provider whose text begins with its own "; ": the note does too.</summary>
    public string Appended(string provider, Func<string?> summary)
    {
        try
        {
            return summary() ?? string.Empty;
        }
        catch (Exception exception)
        {
            Report(provider, exception);

            return $"; {provider} failed";
        }
    }

    /// <summary>Runs a step of <paramref name="provider"/> that gives no text; false when it threw.</summary>
    public bool Run(string provider, Action step)
    {
        try
        {
            step();

            return true;
        }
        catch (Exception exception)
        {
            Report(provider, exception);

            return false;
        }
    }

    /// <summary>The provider's first exception goes to the log, with its stack; later ones only leave their note.</summary>
    private void Report(string provider, Exception exception)
    {
        lock (_gate)
        {
            if (!_failed.Add(provider))
            {
                return;
            }
        }

        _log.Error($"[sample] {provider} threw; its part of the line is left out whenever it does (logged once): {exception}");
    }
}
