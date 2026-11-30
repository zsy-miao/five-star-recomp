// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Pipelines;

/// <summary>
/// One lock per pipeline name, held only while a thread uses that name. A pipeline library takes loads of different
/// names side by side, but two threads loading the same name must be serialized by the caller (d3d12.h,
/// ID3D12PipelineLibrary): the load may update that pipeline's entry in place. The game asks for the same desktop
/// pipeline from several build threads at once while it loads, and the driver faulted in LoadPipeline.
/// </summary>
internal sealed class PipelineNameGate
{
    private readonly Dictionary<string, Holder> _held = new(StringComparer.Ordinal);

    /// <summary>Names a thread holds or waits for (tests).</summary>
    public int Held
    {
        get
        {
            lock (_held)
            {
                return _held.Count;
            }
        }
    }

    /// <summary>Waits until no other thread holds <paramref name="name"/>, then holds it until <see cref="Exit"/>.</summary>
    public void Enter(string name)
    {
        Holder? holder;

        lock (_held)
        {
            if (!_held.TryGetValue(name, out holder))
            {
                holder = new Holder();
                _held.Add(name, holder);
            }

            holder.Users++;
        }

        Monitor.Enter(holder);
    }

    /// <summary>Lets the next thread waiting for <paramref name="name"/> in.</summary>
    public void Exit(string name)
    {
        Holder holder;

        lock (_held)
        {
            holder = _held[name];

            if (--holder.Users == 0)
            {
                _held.Remove(name);
            }
        }

        Monitor.Exit(holder);
    }

    private sealed class Holder
    {
        public int Users { get; set; }
    }
}
