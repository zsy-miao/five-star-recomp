// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using FiveStar.Formats.Memory;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Shims;

namespace FiveStar.Loader.Memory;

/// <summary>
/// <c>--memory-census</c>: who reads and writes each 64 KiB block of game memory, to choose where each block should
/// live (docs/physical-memory.md). The CPU's writes come from write watch (memory the game commits, made with
/// MEM_WRITE_WATCH) and, with reads, from guards sampled over XMem pages (<see cref="CensusGuards"/>); the GPU's from
/// what the command lists and views name at record time (programs that compute addresses are not seen); DirectStorage
/// writes, remaps and Maps from their shims. A scan thread drains and arms every <see cref="ScanInterval"/>, and the
/// whole census goes to <see cref="Path"/> every <see cref="WriteScans"/> scans and when the run ends (a crash
/// keeps the last one). Off by default; counting costs an interlocked add per event.
/// </summary>
internal sealed class MemoryCensus : IDisposable
{
    /// <summary>The scan thread's period.</summary>
    public static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(2);

    /// <summary>Scans between two writes of the file.</summary>
    private const int WriteScans = 15;

    private const int MebibyteShift = 20;

    private readonly XMemPhysicalMemory _memory;
    private readonly Func<ulong, bool> _isGame;
    private readonly Func<long> _presents;
    private readonly LoaderLog _log;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _writeGate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<CensusStorageRow> _storage = [];
    private Thread? _thread;
    private long _scans;
    private long _scanTicks;
    private long _longestScan;

    public MemoryCensus(string path, XMemPhysicalMemory memory, Func<ulong, bool> isGame, Func<long> presents, LoaderLog log)
    {
        Path = path;
        _memory = memory;
        _isGame = isGame;
        _presents = presents;
        _log = log;

        Passes = new CensusPasses(Allocations);
        Guards.GameRead = Passes.CpuRead;
    }

    /// <summary>The census of this run; null without <c>--memory-census</c>.</summary>
    public static MemoryCensus? Active { get; private set; }

    /// <summary>Where the census is written.</summary>
    public string Path { get; }

    public CensusBlocks Blocks { get; } = new();

    public CensusAllocations Allocations { get; } = new();

    public CensusWriteWatch WriteWatch { get; } = new();

    public CensusGuards Guards { get; } = new();

    /// <summary>The GPU accesses lists name, by the pipeline bound at the time.</summary>
    public CensusPasses Passes { get; }

    /// <summary>Makes <paramref name="census"/> the active one and starts its scans.</summary>
    public static void Start(MemoryCensus census)
    {
        Active = census;
        StorageCensus.Enabled = true;
        census._thread = new Thread(census.Run) { IsBackground = true, Name = "fivestar memory census" };
        census._thread.Start();
        string guards = "no page";

        if (CensusGuards.Enabled)
        {
            guards = $"1 mapped page in {CensusGuards.Stride}";
        }

        census._log.Info($"[memory census] on: {census.Path}, written every {ScanInterval.TotalSeconds * WriteScans} s; guards on {guards}");
    }

    /// <summary>The GPU reads (or writes) [<paramref name="address"/>, + <paramref name="bytes"/>) at a console address: counted at its CPU page.</summary>
    [HotPath]
    public static void Gpu(ulong address, ulong bytes, bool write)
    {
        if (write)
        {
            Shims.D3D12X.BarHeapMemory.NamedWrite(address, bytes);
        }

        var census = Active;

        if (census is null || address == 0)
        {
            return;
        }

        ulong cpu = (ulong)census._memory.CpuAddress((nint)address);
        CensusCounter counter = CensusCounter.GpuRead;

        if (write)
        {
            counter = CensusCounter.GpuWrite;
        }

        census.Blocks.AddRange(cpu, bytes, counter);
    }

    /// <summary>The same, named by a list with <paramref name="pipeline"/> bound: also counted for that pipeline (<see cref="CensusPasses"/>).</summary>
    [HotPath]
    public static void Gpu(ulong address, ulong bytes, bool write, nint pipeline)
    {
        Gpu(address, bytes, write);
        var census = Active;

        if (census is null || address == 0 || pipeline == 0)
        {
            return;
        }

        census.Passes.Add(pipeline, (ulong)census._memory.CpuAddress((nint)address), bytes, write);
    }

    /// <summary>One event of <paramref name="counter"/> over [<paramref name="address"/>, + <paramref name="bytes"/>) (CPU addresses).</summary>
    [HotPath]
    public static void Note(ulong address, ulong bytes, CensusCounter counter)
    {
        var census = Active;

        if (census is null || address == 0)
        {
            return;
        }

        census.Blocks.AddRange((ulong)census._memory.CpuAddress((nint)address), bytes, counter);
    }

    /// <summary>Writes the census now (the run ends).</summary>
    public static void WriteNow()
    {
        Active?.Write();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread?.Join();
        Guards.Disarm();
        Write();
        _stop.Dispose();
    }

    private void Run()
    {
        int scans = 0;

        while (!_stop.Token.WaitHandle.WaitOne(ScanInterval))
        {
            try
            {
                long start = Stopwatch.GetTimestamp();
                Scan();
                ScanTime(Stopwatch.GetElapsedTime(start));

                if (++scans % WriteScans == 0)
                {
                    Write();
                }
            }
            catch (Exception exception)
            {
                _log.Warn($"[memory census] scan failed: {exception.Message}");
            }
        }
    }

    /// <summary>The census's own cost: its scan thread's time per scan (write watch, guard drain and arming).</summary>
    private void ScanTime(TimeSpan elapsed)
    {
        Interlocked.Increment(ref _scans);
        Interlocked.Add(ref _scanTicks, elapsed.Ticks);

        if (elapsed.Ticks > Interlocked.Read(ref _longestScan))
        {
            Interlocked.Exchange(ref _longestScan, elapsed.Ticks);
        }
    }

    private void Scan()
    {
        WriteWatch.Scan(Blocks);

        if (!CensusGuards.Enabled)
        {
            return;
        }

        var (low, high) = _memory.ReservedBounds();
        CensusGuards.SetRange(low, high);
        Guards.Drain(Blocks, _isGame);
        Guards.Scan(_memory, Blocks);
    }

    private void Write()
    {
        lock (_writeGate)
        {
            if (CensusGuards.Enabled)
            {
                Guards.Drain(Blocks, _isGame);
            }

            var allocations = Allocations.Snapshot();
            var blocks = Blocks.Snapshot().Select(b => new CensusBlock(b.Address, CensusAllocations.Find(allocations, b.Address), b.Counts)).ToList();
            _storage.Add(new CensusStorageRow(_clock.Elapsed.TotalSeconds, StorageCensus.Snapshot()));
            var file = new CensusFile(_presents(), _clock.Elapsed.TotalSeconds, allocations, blocks) { Storage = _storage, TicksPerSecond = Stopwatch.Frequency };
            string temporary = Path + ".tmp";

            using (var writer = new StreamWriter(temporary))
            {
                file.Write(writer);
            }

            File.Move(temporary, Path, overwrite: true);
            File.WriteAllText(Path + ".passes.txt", Passes.Report(PassName));
            _log.Detail($"  [memory census] {blocks.Count} blocks, {allocations.Count} allocations written to {Path}; {XMemMemoryTypes.Summary}");
        }
    }

    private static string PassName(nint pipeline)
    {
        return Shims.D3D12X.DebugLayer.GpuTimings.PassName(Shims.D3D12X.QueueProgress.PipelineName(pipeline));
    }

    /// <summary>The sample line's fragment: blocks counted and what the scans could not do.</summary>
    public static string Summary()
    {
        var census = Active;

        if (census is null)
        {
            return string.Empty;
        }

        long scans = Math.Max(1, Interlocked.Read(ref census._scans));
        var mean = TimeSpan.FromTicks(Interlocked.Read(ref census._scanTicks) / scans);
        var longest = TimeSpan.FromTicks(Interlocked.Read(ref census._longestScan));

        return $"; memory census: {scans} scans, {mean.TotalMilliseconds:0.0} ms each (longest {longest.TotalMilliseconds:0.0}); {census.WriteWatch.Bytes >> MebibyteShift} MiB write-watched ({census.WriteWatch.Failures} scans failed); {census.Guards.Hits} guard hits ({census.Guards.Lost} lost), {census.Guards.Refused} guards refused; {census.Blocks.Dropped} counts dropped";
    }
}
