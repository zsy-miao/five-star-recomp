// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using FiveStar.Loader.Shims.D3D12X;
using FiveStar.Loader.Shims.D3D12X.Resources;
using Xunit;

namespace FiveStar.Loader.Tests;

/// <summary>
/// A deferred view's late write removed the view and then wrote the descriptor; a game write of the handle in between
/// was overwritten by the late view. A game write (<see cref="TextureViewHandles.Forget"/>, a copy) that comes while
/// the late write is in progress now waits for it, so the game's descriptor is the one that stays.
/// </summary>
public sealed class DeferredTextureViewsTests
{
    private const nint Handle = 0x1000;
    private const nint Source = 0x2000;
    private const uint Increment = 0x20;
    private const ulong Address = 0x4_0000_0000;
    private const ulong Bytes = 0x10000;

    private static readonly TimeSpan Held = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Done = TimeSpan.FromSeconds(10);

    [Fact]
    public void A_game_write_during_a_late_write_lands_after_it_and_one_before_it_ends_the_wait()
    {
        var views = new TextureViewHandles();

        // The game wrote the handle anew before the late write: nothing is written.
        var first = View();
        views.Deferred.Defer(Handle, first);
        views.Forget(Handle);
        Assert.False(views.Deferred.BeginLateWrite(Handle, first));

        Assert.Equal("game", Interleaved(views, () => views.Forget(Handle)));
        Assert.Equal("game", Interleaved(views, () => views.Copied(Handle, Source, 1, Increment)));
    }

    /// <summary>
    /// Forces the interleaving: the late write has removed its view and not yet written; <paramref name="gameWrite"/>
    /// runs on another thread and must wait until the late write ends. The descriptor's last writer is returned.
    /// </summary>
    private static string Interleaved(TextureViewHandles views, Action gameWrite)
    {
        var view = View();
        views.Deferred.Defer(Handle, view);
        string descriptor = "null";
        bool began = false;

        using var removed = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var late = new Thread(() =>
        {
            began = views.Deferred.BeginLateWrite(Handle, view);
            removed.Set();
            release.Wait();

            if (began)
            {
                descriptor = "late";
                views.Deferred.EndLateWrite();
            }
        });

        var game = new Thread(() =>
        {
            gameWrite();
            descriptor = "game";
        });

        late.IsBackground = true;
        game.IsBackground = true;
        bool gameWaited;

        try
        {
            late.Start();
            removed.Wait();
            game.Start();
            gameWaited = !game.Join(Held);
        }
        finally
        {
            release.Set();
        }

        Assert.True(late.Join(Done));
        Assert.True(game.Join(Done));
        Assert.True(began);
        Assert.Equal(0, views.Deferred.Count);
        Assert.True(gameWaited);

        return descriptor;
    }

    private static DeferredTextureView View()
    {
        var resource = default(ResourceDescription);
        var view = new AddressViewDescription { Address = Address };

        return new DeferredTextureView(1, 0, 0, Bytes, resource, view);
    }
}
