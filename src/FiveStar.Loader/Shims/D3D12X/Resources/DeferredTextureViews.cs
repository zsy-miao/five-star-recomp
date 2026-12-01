// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>
/// The slot-70 texture views left null because no page of their memory was mapped and the textures over such memory
/// had reached <see cref="GpuTextures.UnmappedViewBudget"/>, by the desktop descriptor handle that holds each. On the
/// console such a view reads its memory once the game maps it; here nothing wrote the descriptor again, so a view the
/// budget refused stayed null for as long as the game kept it (0 to 1,007 views of one load, by its timing). A view is
/// remembered with its descs; a page mapped under it makes it due, and the next submission writes it as the game's call
/// would now (<see cref="AddressShaderViews.Replay"/>). A handle written anew forgets its view and a copied descriptor
/// carries it, as <see cref="TextureViewHandles"/> does for the views of textures.
/// </summary>
internal sealed class DeferredTextureViews
{
    private readonly ConcurrentDictionary<nint, DeferredTextureView> _byHandle = new();
    private readonly ConcurrentQueue<nint> _due = new();
    private readonly object _gate = new();

    /// <summary>Held from a late write's <see cref="Remove"/> to the end of its descriptor write (<see cref="BeginLateWrite"/>).</summary>
    private readonly object _lateGate = new();

    /// <summary>The handles of the views over each 64 KiB page, by the page's number (under the lock).</summary>
    private readonly Dictionary<ulong, List<nint>> _byPage = [];
    private int _count;
    private long _sequence;
    private long _rewritten;

    /// <summary>The handle a late write is writing now; 0 for none.</summary>
    private nint _lateHandle;

    /// <summary>
    /// Whether a deferred view is written once a page under it is mapped (default; <c>--no-deferred-views</c> leaves it
    /// null as before, for a comparison).
    /// </summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>The handles holding a deferred view now.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>The waiting handles the game wrote anew, which ended their wait.</summary>
    public long Rewritten => Interlocked.Read(ref _rewritten);

    /// <summary>Called with a view whose handle the game wrote anew while it waited (the trace).</summary>
    public Action<DeferredTextureView>? Forgotten { get; set; }

    /// <summary>The views deferred so far, one more: the next view's <see cref="DeferredTextureView.Sequence"/>.</summary>
    public long NextSequence()
    {
        return Interlocked.Increment(ref _sequence);
    }

    /// <summary><paramref name="handle"/> holds the null view of <paramref name="view"/> from now on.</summary>
    public void Defer(nint handle, DeferredTextureView view)
    {
        lock (_gate)
        {
            RemoveLocked(handle);
            _byHandle[handle] = view;
            Interlocked.Increment(ref _count);

            for (ulong page = view.Address / GpuTexture.PageBytes; page <= (view.Address + view.Bytes - 1) / GpuTexture.PageBytes; page++)
            {
                if (!_byPage.TryGetValue(page, out var handles))
                {
                    handles = [];
                    _byPage[page] = handles;
                }

                handles.Add(handle);
            }
        }

        // A copy of a view whose pages were mapped meanwhile is due with it.
        if (view.Due)
        {
            _due.Enqueue(handle);
        }
    }

    /// <summary>The deferred view <paramref name="handle"/> holds; null for none.</summary>
    public DeferredTextureView? At(nint handle)
    {
        if (Volatile.Read(ref _count) != 0 && _byHandle.TryGetValue(handle, out var view))
        {
            return view;
        }

        return null;
    }

    /// <summary>
    /// The descriptor at <paramref name="handle"/> is written anew (the game writes it after this returns): it no longer
    /// holds a deferred view, and a late write of it in progress finishes first.
    /// </summary>
    [HotPath]
    public void Forget(nint handle)
    {
        if (Volatile.Read(ref _count) != 0 && _byHandle.ContainsKey(handle))
        {
            Rewrite(handle);
        }

        AwaitLateWrite(handle, 1, 1);
    }

    /// <summary>
    /// The game is about to write the <paramref name="count"/> descriptors from <paramref name="first"/>: a late write of
    /// one of them in progress finishes first, so the game's write lands after it. Called after the handles' own
    /// bookkeeping: a late write that removed its view before that set its handle before the removal, so it is seen here.
    /// </summary>
    [HotPath]
    public void AwaitLateWrite(nint first, uint count, uint increment)
    {
        nint late = Volatile.Read(ref _lateHandle);

        if (late == 0 || late < first || (ulong)(late - first) >= (ulong)count * increment)
        {
            return;
        }

        WaitForLateWrite();
    }

    /// <summary>Returns once the late write in progress has ended (it holds the lock until then).</summary>
    private void WaitForLateWrite()
    {
        lock (_lateGate)
        {
        }
    }

    /// <summary>
    /// Starts the late write of <paramref name="view"/> at <paramref name="handle"/>: false when the handle no longer
    /// holds it. On true the caller writes the descriptor and then calls <see cref="EndLateWrite"/>. Without this the
    /// game could write the descriptor between the removal and the late write, which then overwrote the game's view.
    /// </summary>
    public bool BeginLateWrite(nint handle, DeferredTextureView view)
    {
        Monitor.Enter(_lateGate);
        Interlocked.Exchange(ref _lateHandle, handle);

        if (Remove(handle, view))
        {
            return true;
        }

        EndLateWrite();

        return false;
    }

    /// <summary>The late write <see cref="BeginLateWrite"/> started is written: game writes of its handle go on.</summary>
    public void EndLateWrite()
    {
        Volatile.Write(ref _lateHandle, 0);
        Monitor.Exit(_lateGate);
    }

    /// <summary>The game wrote the waiting <paramref name="handle"/> anew.</summary>
    private void Rewrite(nint handle)
    {
        DeferredTextureView? view;

        lock (_gate)
        {
            view = RemoveLocked(handle);
        }

        if (view is not null)
        {
            Interlocked.Increment(ref _rewritten);
            Forgotten?.Invoke(view);
        }
    }

    /// <summary>The descriptor at <paramref name="source"/> is copied to <paramref name="destination"/> (after this returns): the copy holds the deferred view the source holds, or none.</summary>
    [HotPath]
    public void Copied(nint destination, nint source)
    {
        if (Volatile.Read(ref _count) == 0)
        {
            AwaitLateWrite(destination, 1, 1);

            return;
        }

        if (_byHandle.TryGetValue(source, out var view))
        {
            Defer(destination, view);
            AwaitLateWrite(destination, 1, 1);

            return;
        }

        Forget(destination);
    }

    /// <summary>
    /// Memory at [<paramref name="address"/>, + <paramref name="bytes"/>) was mapped or written at <paramref name="present"/>:
    /// the deferred views over it are due at the next submission (<see cref="TakeDue"/>). Returns the views newly due.
    /// </summary>
    public List<DeferredTextureView> Mapped(ulong address, ulong bytes, long present)
    {
        var due = new List<DeferredTextureView>();

        if (Volatile.Read(ref _count) == 0 || bytes == 0)
        {
            return due;
        }

        lock (_gate)
        {
            for (ulong page = address / GpuTexture.PageBytes; page <= (address + bytes - 1) / GpuTexture.PageBytes; page++)
            {
                if (_byPage.TryGetValue(page, out var handles))
                {
                    MarkDue(handles, address, bytes, present, due);
                }
            }
        }

        return due;
    }

    /// <summary>Under the lock: the views of <paramref name="handles"/> over the range become due.</summary>
    private void MarkDue(List<nint> handles, ulong address, ulong bytes, long present, List<DeferredTextureView> due)
    {
        foreach (nint handle in handles)
        {
            var view = _byHandle[handle];

            if (view.Address >= address + bytes || address >= view.Address + view.Bytes)
            {
                continue;
            }

            if (!view.Due)
            {
                view.Due = true;
                view.MappedPresent = present;
                due.Add(view);
            }

            _due.Enqueue(handle);
        }
    }

    /// <summary>The handles made due since the last call that still hold their view, each once.</summary>
    public List<(nint Handle, DeferredTextureView View)> TakeDue()
    {
        var taken = new List<(nint Handle, DeferredTextureView View)>();

        if (_due.IsEmpty)
        {
            return taken;
        }

        var seen = new HashSet<nint>();

        while (_due.TryDequeue(out nint handle))
        {
            if (seen.Add(handle) && _byHandle.TryGetValue(handle, out var view))
            {
                taken.Add((handle, view));
            }
        }

        return taken;
    }

    /// <summary>
    /// The address of the first deferred view that starts inside (<paramref name="address"/>, + <paramref name="bytes"/>);
    /// 0 for none. A texture made at <paramref name="address"/> leaves the memory from there to that view, as it does
    /// for a texture whose views are held (<see cref="GpuTextures.RoomAt"/>).
    /// </summary>
    public ulong FirstInside(ulong address, ulong bytes)
    {
        ulong first = 0;

        if (Volatile.Read(ref _count) == 0 || bytes == 0)
        {
            return first;
        }

        lock (_gate)
        {
            for (ulong page = address / GpuTexture.PageBytes; page <= (address + bytes - 1) / GpuTexture.PageBytes; page++)
            {
                if (!_byPage.TryGetValue(page, out var handles))
                {
                    continue;
                }

                foreach (nint handle in handles)
                {
                    ulong start = _byHandle[handle].Address;

                    if (start > address && start < address + bytes && (first == 0 || start < first))
                    {
                        first = start;
                    }
                }
            }
        }

        return first;
    }

    /// <summary>The handles holding a deferred view that starts at <paramref name="address"/>, with the views.</summary>
    public List<(nint Handle, DeferredTextureView View)> StartingAt(ulong address)
    {
        var found = new List<(nint Handle, DeferredTextureView View)>();

        if (Volatile.Read(ref _count) == 0)
        {
            return found;
        }

        lock (_gate)
        {
            if (_byPage.TryGetValue(address / GpuTexture.PageBytes, out var handles))
            {
                found.AddRange(handles.Select(handle => (handle, _byHandle[handle])).Where(entry => entry.Item2.Address == address));
            }
        }

        return found;
    }

    /// <summary>Every handle holding a deferred view now, with the views (a snapshot).</summary>
    public List<(nint Handle, DeferredTextureView View)> All()
    {
        return [.. _byHandle.Select(entry => (entry.Key, entry.Value))];
    }

    /// <summary><paramref name="handle"/> no longer waits with <paramref name="view"/> (written, or given up); false when it holds another view or none by now.</summary>
    public bool Remove(nint handle, DeferredTextureView view)
    {
        lock (_gate)
        {
            if (!_byHandle.TryGetValue(handle, out var held) || held != view)
            {
                return false;
            }

            RemoveLocked(handle);
        }

        return true;
    }

    /// <summary>Under the lock: <paramref name="handle"/> holds no deferred view any more; the one it held, or null.</summary>
    private DeferredTextureView? RemoveLocked(nint handle)
    {
        if (!_byHandle.TryRemove(handle, out var view))
        {
            return null;
        }

        Interlocked.Decrement(ref _count);

        for (ulong page = view.Address / GpuTexture.PageBytes; page <= (view.Address + view.Bytes - 1) / GpuTexture.PageBytes; page++)
        {
            if (_byPage.TryGetValue(page, out var handles) && handles.Remove(handle) && handles.Count == 0)
            {
                _byPage.Remove(page);
            }
        }

        return view;
    }
}
