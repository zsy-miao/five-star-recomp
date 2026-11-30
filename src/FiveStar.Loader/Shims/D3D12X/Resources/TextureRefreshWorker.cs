// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using FiveStar.Loader.Native;
using FiveStar.Loader.Shims.Xg;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Refreshes the textures memory changed under (<see cref="GpuTextures.MarkWritten(ulong, ulong)"/>: a DirectStorage write, a page
/// mapped) page by page and off the submitting thread. A texture's written pages are read and hashed one by one
/// against <see cref="GpuTexture.PageHashes"/>; only the subresources (mips, slices) a changed page lies in are
/// detiled and uploaded, read whole from memory. A background thread takes the textures as they are marked; a
/// submission (<see cref="Settle"/>) takes the ones left and waits for those in progress, so every texture marked
/// before a submission is current for it. one boot's whole-texture refresh on the submitting thread cost 19 ms a frame.
/// </summary>
internal sealed unsafe class TextureRefreshWorker : IDisposable
{
    /// <summary>How long the thread sleeps between looks when nothing signals it.</summary>
    private const int IdleMilliseconds = 50;

    /// <summary>A submission's wait for refreshes in progress, between looks at their count.</summary>
    private const int WaitMilliseconds = 1;

    private const int BitsPerWord = 64;

    /// <summary>The self-check's pages per wake of the worker (at most 20 a second when idle: about 20 MiB/s read).</summary>
    private const int SelfCheckPages = 16;
    /// <summary>
    /// Threads a submission refreshes the queued textures on: half the logical processors, at least one. The game's
    /// thread waits for the whole queue there anyway, and reading, hashing and detiling a texture run outside the
    /// uploader's lock; a loading screen queued about 1,300 textures between two summaries, and one thread took up to
    /// 16.8 s a frame refreshing them, past the game's 30 s hang watchdog.
    /// </summary>
    internal static readonly int SettleThreads = Math.Max(1, Environment.ProcessorCount / 2);

    private readonly GpuTextures _textures;
    private readonly GameMemorySource _source;
    private readonly ConcurrentDictionary<GpuTexture, byte> _marked = new();
    private readonly ConcurrentDictionary<GpuTexture, byte> _deferred = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly ManualResetEventSlim _idle = new(true);
    private readonly object _startGate = new();
    private Thread? _thread;
    private nint _device;
    private int _busy;
    private int _queued;
    private long _lastSelfCheck;
    private volatile bool _stopping;

    public TextureRefreshWorker(GpuTextures textures, GameMemorySource source)
    {
        _textures = textures;
        _source = source;
    }

    /// <summary>Queues <paramref name="texture"/> (its written pages already marked) for a refresh.</summary>
    public void Add(GpuTexture texture)
    {
        if (_marked.TryAdd(texture, 0))
        {
            Interlocked.Increment(ref _queued);
            _textures.Counters.Add(GpuResourceEvent.Written);
            _signal.Set();
        }
    }

    /// <summary>
    /// Before a submission on <paramref name="device"/>: refreshes the queued textures on this thread along with the
    /// worker, and waits until none is in progress. Starts the worker the first time.
    /// </summary>
    public void Settle(nint device)
    {
        Start(device);
        _textures.Conversion.DrainGuards();

        if (!WaitAtSubmit)
        {
            _signal.Set();

            return;
        }

        Flush(device);
    }

    /// <summary>Refreshes everything queued on this thread along with the worker and waits until none is in progress.</summary>
    public void Flush(nint device)
    {
        Start(device);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();

        if (Volatile.Read(ref _queued) > 0)
        {
            Parallel.ForEach(_marked.Keys, new ParallelOptions { MaxDegreeOfParallelism = SettleThreads }, texture => TextureUploadProfile.As(TextureUploadProfile.Submission, () => Take(device, texture)));
        }

        // The event can be set a moment before another refresh begins; the count decides.
        while (Volatile.Read(ref _busy) > 0)
        {
            _idle.Wait(WaitMilliseconds);
        }

        TextureRefreshStats.AddWait(start);
    }

    /// <summary>
    /// <c>--texture-refresh-wait</c>: a submission refreshes what is queued and waits for refreshes in progress, so a
    /// texture written before it is current for it. Off by default: the refresh worker's threads take the queue and a
    /// streamed mip, a CPU write or a video frame reaches the GPU at most a frame later, off the submitting threads
    /// (59 to 124 ms of the submit path a frame went to the refresh).
    /// </summary>
    public static bool WaitAtSubmit { get; set; }

    public void Dispose()
    {
        _stopping = true;
        _signal.Set();
        _thread?.Join();
        _signal.Dispose();
        _idle.Dispose();
    }

    /// <summary>The content hash of each <see cref="GpuTexture.PageBytes"/> page of the texture's bytes at <paramref name="source"/>.</summary>
    public static ulong[] HashPages(GpuTexture texture, byte* source)
    {
        var hashes = new ulong[texture.Pages];

        for (int page = 0; page < hashes.Length; page++)
        {
            var (offset, length) = PageRange(texture, page);
            hashes[page] = ContentHash.Of(source + offset, length);
        }

        return hashes;
    }

    /// <summary>One hash of all the page hashes: the texture's <see cref="GpuTexture.UploadedHash"/>.</summary>
    public static ulong Combined(ulong[] pages)
    {
        fixed (ulong* hashes = pages)
        {
            return ContentHash.Of((byte*)hashes, (ulong)pages.Length * sizeof(ulong));
        }
    }

    /// <summary>
    /// The subresources of <paramref name="surface"/> (<paramref name="count"/> of them) a changed page of
    /// <paramref name="changed"/> lies in, and in <paramref name="needed"/> the pages those span (to read whole).
    /// </summary>
    public static bool[] Affected(in XgSurface surface, int count, bool[] changed, bool[] needed)
    {
        var affected = new bool[count];

        for (int subresource = 0; subresource < count; subresource++)
        {
            var (start, end) = XgSubresourceSpans.Of(surface, subresource);

            if (end <= start)
            {
                continue;
            }

            int first = (int)(start / GpuTexture.PageBytes);
            int last = (int)((end - 1) / GpuTexture.PageBytes);

            for (int page = first; page <= last && !affected[subresource]; page++)
            {
                affected[subresource] = changed[page];
            }

            if (affected[subresource])
            {
                Array.Fill(needed, true, first, last - first + 1);
            }
        }

        return affected;
    }

    private void Start(nint device)
    {
        if (_thread is not null)
        {
            return;
        }

        lock (_startGate)
        {
            if (_thread is not null)
            {
                return;
            }

            Volatile.Write(ref _device, device);
            _thread = new Thread(Run) { IsBackground = true, Name = "fivestar texture refresh" };
            _thread.Start();
        }
    }

    private void Run()
    {
        while (!_stopping)
        {
            _signal.WaitOne(IdleMilliseconds);
            _textures.Conversion.DrainGuards();

            if (Volatile.Read(ref _queued) > 0)
            {
                Drain(Volatile.Read(ref _device));
            }

            SelfCheck(Volatile.Read(ref _device));
        }
    }

    /// <summary>Refreshes queued textures until none is left. A texture counts as in progress before it leaves the queue.</summary>
    private void Drain(nint device)
    {
        // On SettleThreads threads: reading, hashing and detiling run outside the uploader's lock.
        Parallel.ForEach(_marked.Keys, new ParallelOptions { MaxDegreeOfParallelism = SettleThreads }, texture => TextureUploadProfile.As(TextureUploadProfile.Worker, () => TakeOrDefer(device, texture)));
    }

    /// <summary>
    /// <c>--texture-convert-once</c>: a texture already uploaded by a partial refresh this frame waits for the next one,
    /// its marks kept, so a stream written in chunks costs one upload a frame (one boot made 21,800 partial uploads of a
    /// texture already uploaded that frame). The frame check puts them back (<see cref="NextFrame"/>).
    /// </summary>
    private void TakeOrDefer(nint device, GpuTexture texture)
    {
        if (TextureConversion.Active is not null && texture.UploadedFrame == TextureRefreshCauses.CurrentFrame && _marked.TryRemove(texture, out _))
        {
            Interlocked.Decrement(ref _queued);
            _deferred.TryAdd(texture, 0);
            _textures.Counters.Add(GpuResourceEvent.UploadDeferred);

            return;
        }

        Take(device, texture);
    }

    /// <summary>
    /// A new frame: the textures held back for having been uploaded in the last one are queued again, all of them.
    /// Spreading them over frames (32 MiB a frame) left as many frames past 256 ms of upload work (294) as
    /// releasing all at once (291; without holding: 254), so the difference does not come from here.
    /// </summary>
    public void NextFrame()
    {
        foreach (var texture in _deferred.Keys)
        {
            if (_deferred.TryRemove(texture, out _))
            {
                Add(texture);
            }
        }
    }

    /// <summary>Refreshes <paramref name="texture"/> if it is still queued; it counts as in progress before it leaves the queue.</summary>
    /// <summary>
    /// Refreshes <paramref name="texture"/> (its pages marked) on this thread now, taking it off the queue if it was
    /// there: for textures the CPU writes whole each frame (a video plane), which the worker could read half-written.
    /// </summary>
    public void RefreshNow(nint device, GpuTexture texture)
    {
        Begin();

        try
        {
            if (_marked.TryRemove(texture, out _))
            {
                Interlocked.Decrement(ref _queued);
            }

            Refresh(device, texture);
        }
        finally
        {
            End();
        }
    }

    private void Take(nint device, GpuTexture texture)
    {
        Begin();

        try
        {
            // A CPU-mapped texture converted once keeps its marks for the frame check, which reads it on the submitting
            // thread once the game has written the frame's bytes (read here, a video showed a band of the next frame).
            if (_marked.TryRemove(texture, out _))
            {
                Interlocked.Decrement(ref _queued);

                if (!(texture.Watched && texture.Converted))
                {
                    Refresh(device, texture);
                }
            }
        }
        finally
        {
            End();
        }
    }

    private void Begin()
    {
        if (Interlocked.Increment(ref _busy) == 1)
        {
            _idle.Reset();
        }
    }

    private void End()
    {
        if (Interlocked.Decrement(ref _busy) == 0)
        {
            _idle.Set();
        }
    }

    private void Refresh(nint device, GpuTexture texture)
    {
        if (_textures.Registry.Find(texture.Address) != texture || texture.GpuWritten || texture.CopiedInto || texture.Layout.PlaneCount != 1)
        {
            texture.TakeDirty();

            return;
        }

        _textures.Counters.Add(GpuResourceEvent.WrittenRefreshed);
        TextureRefreshStats.AddWritten();

        lock (texture.RefreshGate)
        {
            // Converted once: its pages are armed before they are read, so a CPU write after the read faults and is seen.
            _textures.Conversion.BeforeRead(texture);
            var dirty = texture.TakeDirty();
            var reported = texture.TakeReported();
            int causes = texture.TakeCauses();

            if (dirty is null)
            {
                return;
            }

            if (texture.PageHashes is not null && texture.UploadedHash != 0)
            {
                RefreshPages(device, texture, dirty, reported, causes);

                return;
            }
        }

        // Never filled yet: the whole texture (which takes the gate itself).
        _textures.RefreshWhole(device, texture);
    }

    /// <summary>Reads the written pages, and uploads the subresources a changed one lies in.</summary>
    private void RefreshPages(nint device, GpuTexture texture, ulong[] dirty, ulong[]? reported, int causes)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        ulong bytes = 0;

        var hashes = texture.PageHashes!;
        byte* buffer = GpuTextures.CopyBuffer(texture.Size);
        var changed = new bool[hashes.Length];
        var read = new bool[hashes.Length];
        var fresh = (ulong[])hashes.Clone();
        bool any = false;

        for (int page = 0; page < hashes.Length; page++)
        {
            if ((dirty[page / BitsPerWord] & (1UL << (page % BitsPerWord))) == 0)
            {
                continue;
            }

            ReadPage(texture, page, buffer);
            read[page] = true;

            var (offset, length) = PageRange(texture, page);
            bytes += length;
            fresh[page] = ContentHash.Of(buffer + offset, length);
            changed[page] = fresh[page] != hashes[page];
            any |= changed[page];

            // The memory census: bytes that changed though no write was reported (only a view check found them).
            if (changed[page] && !GpuTexture.IsSet(reported, page) && !texture.ReportedNow(page))
            {
                Memory.MemoryCensus.Note(texture.Address + offset, 1, Formats.Memory.CensusCounter.Unreported);
            }
        }

        if (!any)
        {
            TextureRefreshStats.AddRead(start, bytes);
            _textures.Counters.Add(GpuResourceEvent.UploadSkipped);

            return;
        }

        var layout = texture.Layout;
        var plane = layout.Planes[0];
        var needed = new bool[hashes.Length];
        var affected = Affected(layout, plane.MipCount * plane.Slices, changed, needed);

        for (int page = 0; page < needed.Length; page++)
        {
            if (needed[page] && !read[page])
            {
                ReadPage(texture, page, buffer);
                bytes += PageRange(texture, page).Length;
            }
        }

        TextureRefreshStats.AddRead(start, bytes);
        Upload(device, texture, buffer, affected, fresh, changed, causes);
    }

    private void Upload(nint device, GpuTexture texture, byte* buffer, bool[] affected, ulong[] fresh, bool[] changed, int causes)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        bool uploaded = _textures.Uploader.Upload(device, texture, buffer, affected);
        TextureRefreshStats.AddUpload(start, UploadedBytes(texture, affected));
        TextureUploadProfile.Filled(start, UploadedBytes(texture, affected));

        if (uploaded)
        {
            texture.PageHashes = fresh;
            texture.UploadedHash = Combined(fresh);
            _textures.Counters.Add(GpuResourceEvent.UploadPartial);
            TextureRefreshCauses.Uploaded(texture, causes, UploadedBytes(texture, affected));
            TextureCreationFills.Again(texture);

            return;
        }

        // Not uploaded: the changed pages stay written, for the next refresh to try again.
        for (int page = 0; page < changed.Length; page++)
        {
            if (changed[page])
            {
                var (offset, length) = PageRange(texture, page);
                texture.MarkPages(offset, offset + length);
            }
        }

        _textures.ReportFailure(texture);
    }

    /// <summary>The console bytes of the subresources <paramref name="affected"/> names (<see cref="XgSubresourceSpans"/>).</summary>
    private static ulong UploadedBytes(GpuTexture texture, bool[] affected)
    {
        ulong bytes = 0;

        for (int subresource = 0; subresource < affected.Length; subresource++)
        {
            if (affected[subresource])
            {
                var (start, end) = XgSubresourceSpans.Of(texture.Layout, subresource);
                bytes += end - start;
            }
        }

        return bytes;
    }

    /// <summary>
    /// <c>--texture-convert-once</c>'s self-check, between the worker's drains: up to <see cref="SelfCheckPages"/> pages
    /// of converted textures (round robin) read again and compared with what was uploaded. New bytes with nothing
    /// reported or guarded refresh the texture and make it suspect; a suspect texture found so again is polled.
    /// </summary>
    private void SelfCheck(nint device)
    {
        var conversion = _textures.Conversion;

        long now = Environment.TickCount64;

        if (TextureConversion.Active is null || device == 0 || now - _lastSelfCheck < IdleMilliseconds)
        {
            return;
        }

        _lastSelfCheck = now;
        int pages = 0;

        while (pages < SelfCheckPages && conversion.NextToCheck() is GpuTexture texture)
        {
            pages += texture.Pages;

            if (Stale(texture))
            {
                Suspected(texture);
            }
            else
            {
                texture.Suspect = false;
                _textures.Counters.Add(GpuResourceEvent.SelfChecked);
            }

            conversion.Checked(texture);
        }
    }

    /// <summary>Whether a page of the texture differs from its hash at the last upload, with no write waiting to refresh it.</summary>
    private bool Stale(GpuTexture texture)
    {
        lock (texture.RefreshGate)
        {
            var hashes = texture.PageHashes;

            if (hashes is null || texture.UploadedHash == 0 || texture.HasDirty)
            {
                return false;
            }

            byte* buffer = GpuTextures.CopyBuffer(texture.Size);

            for (int page = 0; page < hashes.Length; page++)
            {
                ReadPage(texture, page, buffer);
                var (offset, length) = PageRange(texture, page);

                if (ContentHash.Of(buffer + offset, length) != hashes[page])
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The self-check found new bytes: unless a write was reported meanwhile, refreshed and suspect, or polled when suspect already.</summary>
    private void Suspected(GpuTexture texture)
    {
        _textures.Conversion.DrainGuards();

        if (texture.HasDirty)
        {
            return;
        }

        _textures.Counters.Add(GpuResourceEvent.SelfCheckStale);

        if (texture.Suspect)
        {
            _textures.Conversion.Demote(texture, TextureFillReason.SelfCheck);
        }

        texture.Suspect = true;
        texture.MarkPages(0, texture.Size);
        texture.MarkCause(TextureRefreshCauses.SelfCheck);
        Add(texture);
    }

    /// <summary>Copies page <paramref name="page"/> of the texture's memory into its place in <paramref name="buffer"/> (zeros where nothing is readable).</summary>
    private void ReadPage(GpuTexture texture, int page, byte* buffer)
    {
        var (offset, length) = PageRange(texture, page);
        ulong address = texture.Address + offset;

        if (_source.InReservation(address))
        {
            _source.Gather(address, length, buffer + offset);

            return;
        }

        byte* memory = _source.Find(address, length);
        nuint done = 0;

        // Video memory read through the BAR (--bar-graphics-memory): streaming loads, as a plain read runs at about 50 MB/s.
        if (memory != null && BarHeapMemory.Contains((nint)memory, length))
        {
            WriteCombinedReads.Copy(memory, buffer + offset, length);

            return;
        }

        if (memory == null || Kernel32.ReadProcessMemory(Kernel32.GetCurrentProcess(), (nint)memory, buffer + offset, (nuint)length, &done) == 0 || done != (nuint)length)
        {
            new Span<byte>(buffer + offset, (int)length).Clear();
        }
    }

    internal static (ulong Offset, ulong Length) PageRange(GpuTexture texture, int page)
    {
        ulong offset = (ulong)page * GpuTexture.PageBytes;

        return (offset, Math.Min(GpuTexture.PageBytes, texture.Size - offset));
    }
}
