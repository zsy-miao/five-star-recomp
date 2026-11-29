// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Diagnostics;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// CPU-mapped textures whose bytes change at every frame check (the video planes Bink decodes into) are detiled on the
/// GPU straight from game memory (on by default; <c>--no-gpu-detile</c> turns it off): the GPU reads the texture's
/// pages where the address map has them (<see cref="Binding.GameMemoryViews.Locate"/>) and writes the texture, so the
/// CPU neither reads, hashes nor detiles them nor writes an upload buffer (about 6 MB a frame for a 1080p video).
/// A texture becomes such a stream after <see cref="StreamChecks"/> frame checks in a row uploaded new bytes; it is then
/// filled on the GPU at every frame check without looking at its bytes. Every <see cref="ProbeEvery"/> frame checks it
/// is checked on the CPU twice (the first refills it whole, the second compares), and one that did not change stops
/// being a stream. Anything the GPU path cannot do (a layout the program does not take, a page outside the map, a
/// failed fill) leaves the texture to the CPU path for that frame check. The frame check is the CPU path's moment too:
/// the game has written the frame's bytes by its first submission after a present.
/// </summary>
internal sealed class GpuDetiles
{
    /// <summary>Frame checks in a row that uploaded new bytes before a texture is detiled on the GPU.</summary>
    private const int StreamChecks = 2;

    /// <summary>Every this many frame checks a stream is checked on the CPU, for <see cref="ProbeChecks"/> of them.</summary>
    private const long ProbeEvery = 64;
    private const long ProbeChecks = 2;

    private const int LoggedTextures = 16;
    private const int MebibyteShift = 20;

    private readonly GpuTextures _textures;
    private readonly LoaderLog _log;
    private long _detiled;
    private long _bytes;
    private long _probes;
    private long _unmapped;
    private long _failed;
    private long _streams;

    public GpuDetiles(GpuTextures textures, LoaderLog log)
    {
        _textures = textures;
        _log = log;
    }

    /// <summary>Whether streams are detiled on the GPU (on by default; <c>--no-gpu-detile</c> turns it off).</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>The address map the GPU reads game memory through; null until the device factory sets it.</summary>
    public Binding.GameMemoryViews? Views { get; set; }

    /// <summary>Fills the streams among <paramref name="textures"/> on the GPU; returns the others, for the CPU path.</summary>
    public List<GpuTexture> Refresh(nint device, List<GpuTexture> textures)
    {
        var rest = new List<GpuTexture>(textures.Count);

        foreach (var texture in textures)
        {
            if (!TryDetile(device, texture))
            {
                rest.Add(texture);
            }
        }

        return rest;
    }

    /// <summary>A frame check on the CPU of <paramref name="texture"/> uploaded new bytes, or found them unchanged.</summary>
    public static void Checked(GpuTexture texture, bool uploaded)
    {
        if (uploaded)
        {
            texture.ChangedChecks = Math.Min(texture.ChangedChecks + 1, StreamChecks);

            return;
        }

        texture.ChangedChecks = 0;
        texture.StreamFrames = 0;
    }

    private bool TryDetile(nint device, GpuTexture texture)
    {
        var views = Views;

        // With --evict-windows a window's views are released while a fill may still name them.
        if (!Enabled || views is null || Binding.WindowFeedback.Enabled || texture.ChangedChecks < StreamChecks || !GpuDetileShape.TryOf(texture, out var shape))
        {
            return false;
        }

        long frames = ++texture.StreamFrames;

        if (frames >= ProbeEvery && frames % ProbeEvery < ProbeChecks)
        {
            Interlocked.Increment(ref _probes);

            return false;
        }

        var runs = new List<DetileRun>();

        if (!Runs(views, texture, shape, runs))
        {
            Interlocked.Increment(ref _unmapped);

            return false;
        }

        if (frames == 1)
        {
            NoteStream(texture, runs.Count);
        }

        return Submit(device, texture, runs, shape);
    }

    /// <summary>The mip's bytes as runs of the map's views, pages that continue one view's bytes joined; false when a page has none.</summary>
    private static bool Runs(Binding.GameMemoryViews views, GpuTexture texture, in GpuDetileShape shape, List<DetileRun> runs)
    {
        ulong first = texture.Address + shape.MipStart;
        ulong end = first + shape.MipBytes;

        for (ulong at = first; at < end;)
        {
            ulong next = Math.Min(end, (at & ~(GpuTexture.PageBytes - 1)) + GpuTexture.PageBytes);

            if (!views.Locate(at, out nint buffer, out ulong offset))
            {
                return false;
            }

            if (runs.Count > 0 && runs[^1].Buffer == buffer && runs[^1].Offset + runs[^1].Bytes == offset)
            {
                runs[^1] = runs[^1] with { Bytes = runs[^1].Bytes + (next - at) };
            }
            else
            {
                runs.Add(new DetileRun(buffer, offset, at - first, next - at));
            }

            at = next;
        }

        return true;
    }

    /// <summary>
    /// The fill on the GPU, under the texture's refresh gate as a CPU refresh: its guards armed first (a later CPU
    /// write faults and marks it), its marks taken. A failed fill leaves the texture marked for the CPU path.
    /// </summary>
    private bool Submit(nint device, GpuTexture texture, List<DetileRun> runs, in GpuDetileShape shape)
    {
        lock (texture.RefreshGate)
        {
            _textures.Conversion.BeforeRead(texture);
            texture.TakeDirty();
            texture.TakeReported();
            int causes = texture.TakeCauses();

            if (!_textures.Uploader.UploadDetiled(device, texture, runs, shape))
            {
                texture.MarkPages(0, texture.Size);
                texture.MarkCause(causes);
                Failed(texture);

                return false;
            }

            // The page hashes are of older bytes now: the next CPU check fills it whole.
            texture.UploadedHash = 0;
        }

        Interlocked.Increment(ref _detiled);
        Interlocked.Add(ref _bytes, (long)shape.MipBytes);

        return true;
    }

    private void NoteStream(GpuTexture texture, int runs)
    {
        if (Interlocked.Increment(ref _streams) <= LoggedTextures)
        {
            _log.Info($"  [texture fill] texture at 0x{texture.Address:x} ({texture.Console.Width}x{texture.Console.Height}, format {texture.DesktopFormat}) changes at every frame check: detiled on the GPU from game memory ({runs} runs)");
        }
    }

    private void Failed(GpuTexture texture)
    {
        if (Interlocked.Increment(ref _failed) <= LoggedTextures)
        {
            _log.Warn($"[texture fill] texture at 0x{texture.Address:x}: GPU detile failed ({_textures.Uploader.Failure ?? "no slot"}); filled on the CPU");
        }
    }

    /// <summary>The sample line's fragment.</summary>
    public string Summary()
    {
        if (!Enabled)
        {
            return string.Empty;
        }

        return $"; GPU detiles: {Interlocked.Read(ref _detiled)} fills of {Interlocked.Read(ref _streams)} streams, {Interlocked.Read(ref _bytes) >> MebibyteShift} MiB read by the GPU from game memory, {Interlocked.Read(ref _probes)} CPU probes, {Interlocked.Read(ref _unmapped)} with a page outside the map, {Interlocked.Read(ref _failed)} failed";
    }
}
