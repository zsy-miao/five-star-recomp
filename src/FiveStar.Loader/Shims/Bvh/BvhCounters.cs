// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FiveStar.Loader.Shims.Bvh;

/// <summary>
/// What the acceleration-structure paths did since the start, for the loader's sample line (<see cref="Summary"/>):
/// structures written by kind, instances a TLAS left out, compacting copies, skips by reason and the CPU time spent.
/// <see cref="D3D12X.Pipelines.OnceLog"/> reports only the first skip of each kind; these count every one.
/// </summary>
internal sealed class BvhCounters
{
    /// <summary>Room for the counts and a few skip reasons without the builder growing.</summary>
    private const int SummaryCapacity = 256;

    private readonly ConcurrentDictionary<string, long> _skips = new(StringComparer.Ordinal);
    private long _blases;
    private long _tlases;
    private long _rehydrated;
    private long _copies;
    private long _instancesDropped;
    private long _ticks;

    public long BlasesBuilt => Interlocked.Read(ref _blases);

    public long TlasesBuilt => Interlocked.Read(ref _tlases);

    public long Rehydrated => Interlocked.Read(ref _rehydrated);

    public long Copies => Interlocked.Read(ref _copies);

    /// <summary>Instances whose BLAS header was not that of a built structure (<see cref="InstanceDescs.IsBuilt"/>).</summary>
    public long InstancesDropped => Interlocked.Read(ref _instancesDropped);

    /// <summary>Time spent in builds, rehydrations and copies.</summary>
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _ticks));

    /// <summary>
    /// "ray-tracing structures: B BLAS and T TLAS built (D instances without a built BLAS left out), R rehydrated,
    /// C compacting copies, M ms; skipped: reason N, ...", or "none written" while nothing was.
    /// </summary>
    public string Summary
    {
        get
        {
            CultureInfo invariant = CultureInfo.InvariantCulture;
            var text = new StringBuilder("ray-tracing structures: ", SummaryCapacity);

            if (BlasesBuilt == 0 && TlasesBuilt == 0 && Rehydrated == 0 && Copies == 0)
            {
                text.Append("none written");
            }
            else
            {
                text.Append(invariant, $"{BlasesBuilt} BLAS and {TlasesBuilt} TLAS built ({InstancesDropped} instances without a built BLAS left out), {Rehydrated} rehydrated, {Copies} compacting copies, {Elapsed.TotalMilliseconds:F0} ms");
            }

            KeyValuePair<string, long>[] skips = _skips.ToArray();

            if (skips.Length > 0)
            {
                Array.Sort(skips, MostFrequentFirst);
                text.Append(invariant, $"; skipped: {skips[0].Key} {skips[0].Value}");

                for (int i = 1; i < skips.Length; i++)
                {
                    text.Append(invariant, $", {skips[i].Key} {skips[i].Value}");
                }
            }

            return text.ToString();
        }
    }

    public void Built(bool topLevel)
    {
        if (topLevel)
        {
            Interlocked.Increment(ref _tlases);
        }
        else
        {
            Interlocked.Increment(ref _blases);
        }
    }

    public void RehydrationWritten()
    {
        Interlocked.Increment(ref _rehydrated);
    }

    public void Copied()
    {
        Interlocked.Increment(ref _copies);
    }

    public void Dropped(int instances)
    {
        if (instances > 0)
        {
            Interlocked.Add(ref _instancesDropped, instances);
        }
    }

    public void Skipped(string reason)
    {
        _skips.AddOrUpdate(reason, 1, static (_, count) => count + 1);
    }

    /// <summary>How many times <paramref name="reason"/> was counted.</summary>
    public long Skips(string reason)
    {
        _skips.TryGetValue(reason, out long count);

        return count;
    }

    private static int MostFrequentFirst(KeyValuePair<string, long> a, KeyValuePair<string, long> b)
    {
        int byCount = b.Value.CompareTo(a.Value);

        if (byCount != 0)
        {
            return byCount;
        }

        return string.CompareOrdinal(a.Key, b.Key);
    }

    /// <summary>Adds the time since <paramref name="start"/> (a <see cref="Stopwatch.GetTimestamp"/>).</summary>
    public void Spent(long start)
    {
        Interlocked.Add(ref _ticks, Stopwatch.GetTimestamp() - start);
    }
}
