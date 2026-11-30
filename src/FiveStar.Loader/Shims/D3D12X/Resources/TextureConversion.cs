// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using FiveStar.Loader.Diagnostics;
using FiveStar.Loader.Memory;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// Convert-once (on by default, <c>--no-texture-convert-once</c> turns it off): a read-only texture over XMem pages is
/// converted from the game's bytes when it is made and again only when its memory is written, instead of being read
/// and hashed at every view (about 1.5 to 2.6 GB a 30 s window while the world loads in one boot). The writes it is told
/// of: DirectStorage requests (at every address their frames are mapped at,
/// <see cref="XMemPhysicalMemory.ReportEveryMapping"/>), pages mapped under it, and CPU writes, caught by write guards
/// on its pages (<see cref="WriteGuards"/>: armed before each read of its bytes, so a later write always faults).
/// Anything it cannot follow makes the texture polled, the old path, with the reason (<see cref="TextureFillReason"/>):
/// memory outside XMem pages, a CPU mapping, a page that could not be guarded, a GPU
/// write the lists name, or the self-check (a sample of converted textures read again in the background) finding new
/// bytes twice with nothing reported. This class decides every change of state and logs each with its reason.
/// </summary>
internal sealed class TextureConversion
{
    /// <summary>State changes logged in full; past them, a line per reason at every power of two.</summary>
    private const int LoggedChanges = 32;

    /// <summary>Guard hits after which a page is no longer guarded and its textures are polled.</summary>
    private const int MostHits = 16;

    private static readonly int Reasons = Enum.GetValues<TextureFillReason>().Length;

    private readonly GpuTextures _textures;
    private readonly XMemPhysicalMemory _memory;
    private readonly LoaderLog _log;
    private readonly ConcurrentQueue<GpuTexture> _checks = new();
    private readonly long[] _byReason = new long[Reasons];

    /// <summary>Guard hits per page, read and written under the guards' drain only.</summary>
    private readonly Dictionary<nint, int> _pageHits = [];

    /// <summary>Pages given up for their CPU writes: a texture made over one later is polled at once.</summary>
    private readonly ConcurrentDictionary<nint, byte> _unguarded = new();
    private long _converted;
    private long _logged;

    public TextureConversion(GpuTextures textures, XMemPhysicalMemory memory, LoaderLog log)
    {
        _textures = textures;
        _memory = memory;
        _log = log;
    }

    /// <summary>Whether textures are converted once (on by default; <c>--no-texture-convert-once</c> turns it off).</summary>
    public static bool Enabled { get; set; }

    /// <summary>The conversion of the runtime's textures, for the GPU-write hooks; null when off.</summary>
    public static TextureConversion? Active { get; private set; }

    /// <summary>Makes this the active conversion (the device factory, once).</summary>
    public void Activate()
    {
        if (Enabled)
        {
            Active = this;
            XMemPhysicalMemory.ReportEveryMapping = true;
            _log.Info("  [texture fill] convert-once (--no-texture-convert-once turns it off): read-only textures over XMem pages are converted when made and when their memory is written; views no longer check them");
        }
    }

    /// <summary>A texture was registered: converted once when it can be followed, else polled with the reason.</summary>
    public void Registered(GpuTexture texture)
    {
        texture.Fill = Decide(texture);
        Interlocked.Increment(ref _byReason[(int)texture.Fill]);

        if (texture.Converted)
        {
            Interlocked.Increment(ref _converted);
            _checks.Enqueue(texture);
        }
    }

    private TextureFillReason Decide(GpuTexture texture)
    {
        if (!Enabled)
        {
            return TextureFillReason.Off;
        }

        if (texture.GpuWritten || texture.CopiedInto || texture.Layout.PlaneCount != 1)
        {
            return TextureFillReason.GpuTexture;
        }

        if (!_memory.IsReserved(_memory.CpuAddress((nint)texture.Address)))
        {
            return TextureFillReason.NotXMem;
        }

        return TextureFillReason.Converted;
    }

    /// <summary>
    /// Before the texture's bytes are read (its first fill, every refresh): its mapped read-write pages are armed, so a
    /// CPU write after the read faults and is seen. A page that cannot be armed makes it polled.
    /// </summary>
    public void BeforeRead(GpuTexture texture)
    {
        if (!texture.Converted)
        {
            return;
        }

        EnsureRange();
        ulong first = texture.Address & ~(GpuTexture.PageBytes - 1);

        for (ulong page = first; page < texture.Address + texture.Size; page += GpuTexture.PageBytes)
        {
            nint view = WritableView(page);

            if (view != 0 && _unguarded.ContainsKey(view))
            {
                Demote(texture, TextureFillReason.CpuWrites);

                return;
            }

            if (view != 0 && !WriteGuards.Arm(view))
            {
                Demote(texture, TextureFillReason.Unguarded);

                return;
            }
        }
    }

    /// <summary>Where the CPU writes the page at console address <paramref name="page"/>: its CPU range or its own view when read-write; 0 for none.</summary>
    private nint WritableView(ulong page)
    {
        nint cpu = _memory.CpuAddress((nint)page);

        if (_memory.IsReadWriteView(cpu))
        {
            return cpu;
        }

        if (cpu != (nint)page && _memory.IsReadWriteView((nint)page))
        {
            return (nint)page;
        }

        return 0;
    }

    private void EnsureRange()
    {
        if (!WriteGuards.Ready)
        {
            var (low, high) = _memory.ReservedBounds();
            WriteGuards.SetRange(low, high);
        }
    }

    /// <summary>The texture is polled from now on, for <paramref name="reason"/>; logged.</summary>
    public void Demote(GpuTexture texture, TextureFillReason reason)
    {
        if (!texture.Converted)
        {
            return;
        }

        texture.Fill = reason;
        Interlocked.Decrement(ref _converted);
        long count = Interlocked.Increment(ref _byReason[(int)reason]);
        Log(texture, reason, count);
    }

    private void Log(GpuTexture texture, TextureFillReason reason, long count)
    {
        if (Interlocked.Increment(ref _logged) <= LoggedChanges)
        {
            var console = texture.Console;
            _log.Info($"  [texture fill] 0x{texture.Address:x} ({console.Width}x{console.Height}, format {console.Format}, {texture.Size} bytes): converted -> polled, {reason}");
        }
        else if ((count & (count - 1)) == 0)
        {
            _log.Info($"  [texture fill] {count} textures polled for {reason}");
        }
    }

    /// <summary>The GPU writes [<paramref name="address"/>, + <paramref name="bytes"/>) at a console address: converted textures there are polled.</summary>
    [HotPath]
    public static void GpuWrote(ulong address, ulong bytes)
    {
        var active = Active;

        if (active is not null && address != 0)
        {
            active.DemoteOver(address, bytes);
        }
    }

    private void DemoteOver(ulong address, ulong bytes)
    {
        foreach (var texture in _textures.Registry.Overlapping(address, Math.Max(bytes, 1)))
        {
            Demote(texture, TextureFillReason.GpuWrite);
        }
    }

    /// <summary>
    /// The kernel is about to write [<paramref name="address"/>, + <paramref name="bytes"/>) (a file read into it, a CPU
    /// address): guarded pages there are made writable, so the read does not fail with ERROR_NOACCESS, and the textures
    /// over them are polled from now on, as their memory is written where no guard sees it.
    /// </summary>
    public static void KernelWrites(ulong address, ulong bytes)
    {
        var active = Active;

        if (active is null || address == 0 || bytes == 0)
        {
            return;
        }

        for (ulong page = address & ~(GpuTexture.PageBytes - 1); page < address + bytes; page += GpuTexture.PageBytes)
        {
            if (WriteGuards.Disarm((nint)page))
            {
                active.KernelWrote((nint)page);
            }
        }
    }

    private void KernelWrote(nint page)
    {
        nint alias = _memory.GpuAlias(page);

        foreach (var texture in _textures.Registry.Overlapping((ulong)page, GpuTexture.PageBytes))
        {
            Demote(texture, TextureFillReason.KernelWrite);
        }

        if (alias == 0)
        {
            return;
        }

        foreach (var texture in _textures.Registry.Overlapping((ulong)alias, GpuTexture.PageBytes))
        {
            Demote(texture, TextureFillReason.KernelWrite);
        }
    }

    /// <summary>
    /// The CPU wrote guarded pages since the last drain: each is armed again first (a later write faults again), then
    /// the textures over it are marked written. A full ring marks every converted texture whole.
    /// </summary>
    public void DrainGuards()
    {
        if (Active is null)
        {
            return;
        }

        WriteGuards.Drain(Written, WrittenAll);
    }

    /// <summary>
    /// A guarded page was written: armed again when a converted texture is still over it (before the textures are marked,
    /// so the refresh reads after it), or given up after <see cref="MostHits"/> hits (the CPU writes data that shares the
    /// page; each arming costs a VirtualProtect, which stalls every core), its textures polled.
    /// </summary>
    private void Written(nint page)
    {
        _textures.Counters.Add(GpuResourceEvent.ConvertGuardHit);
        nint alias = _memory.GpuAlias(page);
        var over = _textures.Registry.Overlapping((ulong)page, GpuTexture.PageBytes);
        IReadOnlyList<GpuTexture> overAlias = [];

        if (alias != 0)
        {
            overAlias = _textures.Registry.Overlapping((ulong)alias, GpuTexture.PageBytes);
        }

        int hits = _pageHits.GetValueOrDefault(page) + 1;
        _pageHits[page] = hits;

        if (hits >= MostHits)
        {
            _unguarded.TryAdd(page, 0);
            _ = WriteGuards.Disarm(page);
            DemoteAll(over, TextureFillReason.CpuWrites);
            DemoteAll(overAlias, TextureFillReason.CpuWrites);
        }
        else if (over.Any(t => t.Converted) || overAlias.Any(t => t.Converted))
        {
            _ = WriteGuards.Arm(page);
        }

        _textures.MarkWritten((ulong)page, GpuTexture.PageBytes, TextureRefreshCauses.Guard);

        if (alias != 0)
        {
            _textures.MarkWritten((ulong)alias, GpuTexture.PageBytes, TextureRefreshCauses.Guard);
        }
    }

    private void DemoteAll(IReadOnlyList<GpuTexture> textures, TextureFillReason reason)
    {
        foreach (var texture in textures)
        {
            Demote(texture, reason);
        }
    }

    private void WrittenAll()
    {
        foreach (var texture in _textures.Registry.Overlapping(0, ulong.MaxValue))
        {
            if (texture.Converted)
            {
                _textures.MarkWritten(texture.Address, texture.Size);
            }
        }
    }

    /// <summary>The next converted texture for the self-check (round robin); null when none is waiting.</summary>
    public GpuTexture? NextToCheck()
    {
        while (_checks.TryDequeue(out var texture))
        {
            if (texture.Converted && _textures.Registry.Find(texture.Address) == texture)
            {
                return texture;
            }
        }

        return null;
    }

    /// <summary>Puts a checked texture back at the end of the self-check's round.</summary>
    public void Checked(GpuTexture texture)
    {
        if (texture.Converted)
        {
            _checks.Enqueue(texture);
        }
    }

    /// <summary>The sample line's fragment; empty when off.</summary>
    public string Summary()
    {
        if (!Enabled)
        {
            return string.Empty;
        }

        var reasons = Enum.GetValues<TextureFillReason>().Where(r => r != TextureFillReason.Converted && Interlocked.Read(ref _byReason[(int)r]) > 0)
            .Select(r => $"{r} {Interlocked.Read(ref _byReason[(int)r])}");

        return $"; texture fill: {Interlocked.Read(ref _converted)} converted once, polled: {string.Join(", ", reasons)}; write guards: {WriteGuards.Armed} armed, {WriteGuards.Hits} hits ({WriteGuards.Lost} lost, {WriteGuards.Unguarded} without a bit), {WriteGuards.Refused} refused";
    }

    /// <summary>Every registered texture with its state, as tab-separated text (<c>--texture-state-dump</c>).</summary>
    public void Dump(string path, long present)
    {
        using var writer = new StreamWriter(path);
        writer.WriteLine("address\tsize\twidth\theight\tmips\tformat\tstate\twatched\tsuspect\tdirty\tuploaded");

        foreach (var texture in _textures.Registry.Overlapping(0, ulong.MaxValue))
        {
            var c = texture.Console;
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{texture.Address:x}\t{texture.Size}\t{c.Width}\t{c.Height}\t{c.MipLevels}\t{c.Format}\t{texture.Fill}\t{texture.Watched}\t{texture.Suspect}\t{texture.HasDirty}\t{texture.UploadedHash != 0}"));
        }

        _log.Info($"  [texture fill] present {present}: texture states written to {path}");
    }
}
