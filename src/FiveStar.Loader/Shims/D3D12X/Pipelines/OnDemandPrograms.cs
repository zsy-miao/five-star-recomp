// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using FiveStar.Shaders.Cache;

namespace FiveStar.Loader.Shims.D3D12X.Pipelines;

/// <summary>
/// The translated programs, made when a pipeline first needs them, as console emulators do: a program the ahead-of-time
/// translation (--translated-dir, optional) and the program cache lack is translated and compiled in this process
/// (<see cref="ProgramProducer"/>) on the <see cref="ProgramWorkers"/>, and its DXIL is kept in the program cache folder
/// for the next boot. The pipeline gets a stand-in until its programs are ready (<see cref="StandInPipelines.Waiting"/>).
/// </summary>
internal sealed class OnDemandPrograms : IProgramLibrary
{
    private const string CauseSeparator = ":";
    private const int CausesShown = 6;

    private readonly ProgramIndex _index;
    private readonly TranslatedProgramLibrary? _translated;
    private readonly TranslatedProgramLibrary _compiled;
    private readonly ProgramProducer _producer;
    private readonly ProgramWorkers _workers;
    private readonly OnceLog _warnings;
    private readonly Func<string>? _compilerCounts;
    private readonly FiveStar.Shaders.Compilation.ShaderOverrides? _overrides;
    private readonly ConcurrentDictionary<string, ProgramJob> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);

    /// <summary>Programs a <c>--skip-pipelines X@superstep</c> text names that this boot decided are not held.</summary>
    private readonly ConcurrentDictionary<string, byte> _decided = new(StringComparer.Ordinal);
    private int _made;
    private int _found;
    private int _ready;
    private long _readyTicks;
    private long _slowestTicks;

    /// <param name="index">The extracted programs.</param>
    /// <param name="translated">The ahead-of-time translation, looked at first; null for none.</param>
    /// <param name="producer">Makes a program's DXIL into the program cache folder.</param>
    /// <param name="workers">Runs the production (started by the caller).</param>
    /// <param name="warnings">Where failures are reported, once per program.</param>
    /// <param name="compilerCounts">The compiler's own counts for the summary (which compiler made the programs); null for none.</param>
    public OnDemandPrograms(ProgramIndex index, TranslatedProgramLibrary? translated, ProgramProducer producer, ProgramWorkers workers, OnceLog warnings, Func<string>? compilerCounts)
    {
        _index = index;
        _translated = translated;
        _compiled = new TranslatedProgramLibrary(index, producer.Folder, null) { DxilPathOf = ReplacedPaths(producer) };
        _overrides = producer.Overrides;

        _producer = producer;
        _workers = workers;
        _warnings = warnings;
        _compilerCounts = compilerCounts;

        Links = new ProducerLinks(producer, workers);
    }

    /// <summary>Producers linked to the pixel shaders they run with.</summary>
    public ProducerLinks Links { get; }

    public long HeldBytes => (_translated?.HeldBytes ?? 0) + _compiled.HeldBytes;

    /// <summary>Programs made, found made, failed by cause, the time to ready and the work waiting.</summary>
    public string Summary
    {
        get
        {
            var ready = Math.Max(1, Volatile.Read(ref _ready));
            var average = TimeSpan.FromTicks(Interlocked.Read(ref _readyTicks) / ready).TotalSeconds;
            var slowest = TimeSpan.FromTicks(Interlocked.Read(ref _slowestTicks)).TotalSeconds;
            // A snapshot: LINQ over the dictionary itself sizes an array by Count, then copies while workers add causes.
            var failures = _failures.ToArray();
            var failed = failures.Sum(entry => entry.Value);
            var causes = string.Join("; ", failures.OrderByDescending(entry => entry.Value).Take(CausesShown).Select(entry => $"{entry.Value} {entry.Key}"));

            return $"programs on demand: {_jobs.Count} asked for, {Made()}, {Volatile.Read(ref _found)} found compiled{_compilerCounts?.Invoke()}, ready after {average:F1} s on average and {slowest:F0} s at most, {failed} failed ({causes}), {_workers.Backlog} queued, {_workers.Running} running, {_workers.WaitingForMemory} waiting for memory, {Links.Summary}";
        }
    }

    /// <summary>"N translated, of which R restored from the content store, C compiled": a translator-only change restores most.</summary>
    private string Made()
    {
        return Describe(Volatile.Read(ref _made), _producer.Restored);
    }

    /// <summary>The made programs as the summary names them: <paramref name="restored"/> of <paramref name="made"/> came from the content store.</summary>
    public static string Describe(int made, int restored)
    {
        return $"{made} translated, of which {restored} restored from the content store, {made - restored} compiled";
    }

    /// <summary>Drops the DXIL read so far; programs in use stay with their users.</summary>
    public void Forget()
    {
        _translated?.Forget();
        _compiled.Forget();
    }

    public TranslatedProgram? Find(ReadOnlySpan<byte> prefix)
    {
        var replaced = Replaced(_index.Find(prefix));

        if (replaced is not null)
        {
            return Load(replaced);
        }

        return _translated?.Find(prefix) ?? _compiled.Find(prefix);
    }

    public IReadOnlyList<string> Names(ReadOnlySpan<byte> prefix)
    {
        return [.. _index.Find(prefix)];
    }

    /// <summary>The program; a replaced one (<c>--shader-overrides</c>) is its replacement, said once.</summary>
    public TranslatedProgram? Load(string name)
    {
        if (_overrides is null || !_overrides.Has(name))
        {
            if (!(_translated?.Has(name) ?? false) && _compiled.Has(name) && !Compiled(name))
            {
                return null;
            }

            return _translated?.Load(name) ?? _compiled.Load(name);
        }

        var program = _compiled.Load(name);

        if (program is not null)
        {
            _warnings.Warn($"override-{name}", $"[override] {name} replaced");
        }

        return program;
    }

    /// <summary>The first of <paramref name="names"/> with a replacement, or null.</summary>
    private string? Replaced(IReadOnlyList<string> names)
    {
        if (_overrides is null)
        {
            return null;
        }

        return names.FirstOrDefault(_overrides.Has);
    }

    /// <summary>The replacements' DXIL paths (<see cref="ProgramProducer.DxilPath"/>) when the producer has any; else null.</summary>
    private static Func<string, string>? ReplacedPaths(ProgramProducer producer)
    {
        if (producer.Overrides is null)
        {
            return null;
        }

        return producer.DxilPath;
    }

    /// <summary>
    /// The extracted programs of <paramref name="prefix"/> to make, in the order a library tries them; null when one of
    /// them is loadable now or none was extracted (the pipeline then fails as without this source). A replaced program
    /// is made from its replacement alone.
    /// </summary>
    public IReadOnlyList<string>? Lacking(ReadOnlySpan<byte> prefix)
    {
        var names = _index.Find(prefix);
        var replaced = Replaced(names);

        if (replaced is not null && _compiled.Has(replaced))
        {
            return null;
        }

        if (replaced is not null)
        {
            return [replaced];
        }

        if (names.Count == 0 || names.Any(name => (_translated?.Has(name) ?? false) || Compiled(name)))
        {
            return null;
        }

        return names;
    }

    /// <summary>
    /// Whether the folder holds the program's DXIL for this boot: one a <c>--skip-pipelines X@superstep</c> text names
    /// only once the job that made it decided this boot that it is not held (its file may be a boot's without the hold).
    /// </summary>
    private bool Compiled(string name)
    {
        return _compiled.Has(name) && (SkippedPipelines.SuperstepText(name) is null || _decided.ContainsKey(name));
    }

    /// <summary>
    /// Makes the first of <paramref name="names"/> that can be made; ends true when one is ready.
    /// <paramref name="urgent"/> when a command list waits for it, so it goes before prefetched work, ordered by how
    /// much the game misses <paramref name="use"/>, the stand-in that waits (none for the warm-up).
    /// </summary>
    public async Task<bool> Request(IReadOnlyList<string> names, bool urgent, StandInUse? use = null)
    {
        foreach (var name in names)
        {
            if (await Job(name, urgent, use).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Makes the first of <paramref name="names"/> that can be made on this thread, for a small program a command list
    /// waits for: a worker would take it only after the queue (a minute or more while loading). A job a worker already
    /// runs, or a heavy one, is left to the workers. True when one is ready.
    /// </summary>
    public bool MakeNow(IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            var job = _jobs.GetOrAdd(name, static key => new ProgramJob(key, Stopwatch.GetTimestamp()));

            if (!job.Done.IsCompleted)
            {
                Run(job, inline: true);
            }

            if (job.Done.IsCompletedSuccessfully && job.Done.Result)
            {
                return true;
            }

            if (!job.Done.IsCompleted)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Queues the programs of the shader prefixes in their order (the pipeline journal's first-use order).</summary>
    public int Prefetch(IEnumerable<byte[]> prefixes)
    {
        var queued = 0;

        foreach (var prefix in prefixes)
        {
            var names = Lacking(prefix);

            if (names is not null)
            {
                _ = Request(names, urgent: false);
                queued++;
            }
        }

        return queued;
    }

    private Task<bool> Job(string name, bool urgent, StandInUse? use)
    {
        var job = _jobs.GetOrAdd(name, static key => new ProgramJob(key, Stopwatch.GetTimestamp()));
        job.WantedBy(use);

        if (job.Queue(urgent))
        {
            _workers.Queue(() => Run(job, inline: false), urgent, () => job.Score);
        }

        return job.Done;
    }

    /// <summary>
    /// Translates the program, then compiles it here or on the heavy thread: on a worker, or <paramref name="inline"/>
    /// on a game thread, then in this process only.
    /// </summary>
    private void Run(ProgramJob job, bool inline)
    {
        if (!job.Start())
        {
            return;
        }

        Guarded(job, () =>
        {
            // A program --skip-pipelines X@superstep names is decided here each boot from its translation (the folder
            // and the compile host know nothing of the hold); an unchanged form is restored from the content store.
            bool decides = SkippedPipelines.SuperstepText(job.Name) is not null;

            if (Settled(job, decides))
            {
                return;
            }

            // On a game thread (a small program made at its first use), never through the compile host: its requests
            // wait behind the host's other work up to two minutes, and the game's main thread waited there while the host
            // linked a foliage producer (several boots stayed on the black loading screen with a warm cache).
            var hosted = inline || decides ? HostedMake.Here : _producer.MakeInHost(job.Name);

            if (hosted.Hosted && hosted.Dxc is null)
            {
                Made(job, hosted.Failure);

                return;
            }

            var form = hosted.Dxc ?? _producer.Prepare(job.Name);

            if (form.Failure is not null)
            {
                Finish(job, form.Failure);

                return;
            }

            if (decides)
            {
                _decided[job.Name] = 0;
            }

            bool dxcOnly = hosted.Dxc is not null || hosted.DxcOnly;

            if (form.Heavy)
            {
                _workers.QueueHeavy(() => Guarded(job, () => Compile(job, form, dxcOnly)));

                return;
            }

            Compile(job, form, dxcOnly);
        });
    }

    /// <summary>
    /// Finishes the job when the folder settles it: its DXIL is there (unless the boot <paramref name="decides"/> the program
    /// itself) or its failure was kept; false when it is to be made.
    /// </summary>
    private bool Settled(ProgramJob job, bool decides)
    {
        if (!decides && _producer.Exists(job.Name))
        {
            Interlocked.Increment(ref _found);
            Finish(job, null);

            return true;
        }

        var kept = _producer.KeptFailure(job.Name);

        if (kept is null)
        {
            return false;
        }

        Finish(job, kept);

        return true;
    }

    /// <summary>A program the compile host made (null) or refused.</summary>
    private void Made(ProgramJob job, string? failure)
    {
        if (failure is null)
        {
            Interlocked.Increment(ref _made);
        }

        Finish(job, failure);
    }

    private void Compile(ProgramJob job, ProgramForm form, bool dxcOnly)
    {
        var failure = _producer.Compile(form, dxcOnly);

        if (failure is null)
        {
            Interlocked.Increment(ref _made);
        }

        Finish(job, failure);
    }

    /// <summary>Runs work for a job; an error ends the job as failed instead of the worker.</summary>
    private void Guarded(ProgramJob job, Action work)
    {
        try
        {
            work();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Finish(job, $"error: {exception.GetType().Name} {exception.Message}");
        }
    }

    private void Finish(ProgramJob job, string? failure)
    {
        if (failure is null)
        {
            _compiled.Arrived(job.Name);

            // The compile host may have made it: its ray-tracing marker is read again.
            RayTracingPrograms.Refresh(job.Name);
            var took = Stopwatch.GetElapsedTime(job.Requested).Ticks;
            Interlocked.Add(ref _readyTicks, took);
            Interlocked.Increment(ref _ready);
            Slowest(took);
            job.Finish(ready: true);

            return;
        }

        _failures.AddOrUpdate(Cause(failure), 1, static (_, count) => count + 1);
        _warnings.Warn($"on-demand-{job.Name}", $"[d3d12_xs] program {job.Name} not made on demand: {failure}");
        job.Finish(ready: false);
    }

    private void Slowest(long ticks)
    {
        var current = Interlocked.Read(ref _slowestTicks);

        while (ticks > current)
        {
            var seen = Interlocked.CompareExchange(ref _slowestTicks, ticks, current);

            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    /// <summary>The cause of a failure ("unsupported", "dxc-fail", "no form"): its text up to the first colon.</summary>
    private static string Cause(string failure)
    {
        var end = failure.IndexOf(CauseSeparator, StringComparison.Ordinal);

        if (end < 0)
        {
            return failure;
        }

        return failure[..end];
    }
}
