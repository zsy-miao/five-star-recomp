// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Shims.D3D12X.Resources;

/// <summary>What happened to a texture or view at a console address; counted by <see cref="GpuResourceCounters"/>.</summary>
internal enum GpuResourceEvent
{
    /// <summary>Slot 133 made a texture.</summary>
    PlacedTexture,

    /// <summary>Slot 70 was called.</summary>
    View,

    /// <summary>A slot-70 view found a registered texture.</summary>
    ViewResolved,

    /// <summary>
    /// A slot-70 view of a GPU-written texture's extent found it among those a newer texture replaced at its address (the
    /// game still draws into it through its old depth or target views): it reads that one, not a null view.
    /// </summary>
    ViewResolvedReplaced,

    /// <summary>A slot-70 view made a texture from the memory at its address.</summary>
    ViewCreatedTexture,

    /// <summary>A slot-70 view describes a buffer (left a null descriptor).</summary>
    ViewBuffer,

    /// <summary>A slot-70 view got a null descriptor (no readable memory, a depth texture or a failed creation).</summary>
    ViewNull,

    /// <summary>
    /// A slot-70 view of a full-format texture asked for another member of its cast family (UNORM_SRGB on UNORM, UINT on
    /// UNORM or FLOAT) and reads in the texture's format: the sRGB decode or the integer reading is lost.
    /// </summary>
    ViewCastLost,

    /// <summary>A slot-70 view of a GPU-written texture asked for a format outside its family (an alias of its bytes) and reads in the texture's.</summary>
    ViewReinterpretLost,

    /// <summary>A texture was filled from memory.</summary>
    Upload,

    /// <summary>A refresh found the memory unchanged.</summary>
    UploadSkipped,

    /// <summary>A refresh was not done: a GPU copy wrote the texture, and its memory does not hold that.</summary>
    UploadKeptCopy,

    /// <summary>A texture a GPU copy wrote had every page mapped to other frames since: filled from memory again (<see cref="GpuTextures.Remapped"/>).</summary>
    RemappedAfterCopy,

    /// <summary>A fill failed: the desktop refused its upload buffer or queue, or the copy did not finish.</summary>
    UploadFailed,

    /// <summary>A texture could not be placed in a shared heap and was committed.</summary>
    PlacedFailed,

    /// <summary>A fill was refused: the console layout does not fit the desktop texture's subresources (left unfilled).</summary>
    UploadRefused,

    /// <summary>A refresh found no page of the texture's memory mapped (or memory outside the XMem reservations not readable): left as it was.</summary>
    UploadUnreadable,

    /// <summary>A refresh read a texture in an XMem reservation page by page, zeros for the pages mapped nowhere.</summary>
    UploadGathered,

    /// <summary>A slot-70 view made a texture over reserved memory no page of which is mapped yet (filled when pages map).</summary>
    ViewCreatedUnmapped,

    /// <summary>
    /// A slot-70 view over reserved memory with no page mapped got no texture: such textures reached
    /// <see cref="GpuTextures.UnmappedViewBudget"/>. Its descriptor is a null view until a page is mapped (<see cref="ViewDeferred"/>).
    /// </summary>
    ViewUnmappedOverBudget,

    /// <summary>A view of a texture retired over unmapped memory, no record naming it, became a null view.</summary>
    ViewNulled,

    /// <summary>A placed texture its first refresh did not fill was filled with zeros (its heap range held an older texture's bytes).</summary>
    UploadZeros,

    /// <summary>A DirectStorage write or a new page mapping changed memory under a texture filled from memory.</summary>
    Written,

    /// <summary>A texture so changed was refreshed before the next submission.</summary>
    WrittenRefreshed,

    /// <summary>A written texture uploaded only the subresources its changed pages lie in (<see cref="TextureRefreshWorker"/>).</summary>
    UploadPartial,

    /// <summary>A slot-70 view queued its texture's page check on the refresh worker.</summary>
    ViewCheckQueued,

    /// <summary>A slot-70 view of a texture checked already this frame: nothing to do.</summary>
    ViewCheckSkipped,

    /// <summary>A null slot-70 view: a buffer view at an address no desktop buffer covers.</summary>
    ViewNullBufferUncovered,

    /// <summary>A null slot-70 view: a buffer view off its buffer's element size, past its end or a raw view off 16 bytes.</summary>
    ViewNullBufferRange,

    /// <summary>A null slot-70 view: a texture view inside a GPU-written texture whose extent it does not match.</summary>
    ViewNullInsideWritten,

    /// <summary>A null slot-70 view: a view of a texture in a typed depth format, which takes no SRV.</summary>
    ViewNullDepth,

    /// <summary>A null slot-70 view: no texture at the address and none could be made from its memory.</summary>
    ViewNullNoTexture,

    /// <summary>A slot-70 buffer view past its desktop buffer's end, written with the elements it holds.</summary>
    ViewBufferClamped,

    /// <summary>A slot-70 buffer view off its element size but on 16 bytes, written as a raw view over the same bytes.</summary>
    ViewBufferRaw,

    /// <summary>A null slot-70 buffer view whose record keeps the heap index: the one kind a program reads.</summary>
    ViewNullBufferKeptIndex,

    /// <summary>A view still held of a texture about to be released became a null view (<see cref="ReleasedTextureViews"/>).</summary>
    ReleaseViewNulled,

    /// <summary>A view still held of a texture about to be released was written over the texture of its shape that replaced it.</summary>
    ReleaseViewRepointed,

    /// <summary>With view liveness noted: a view of a released texture the texture views did not know of (left as it was).</summary>
    ReleaseViewUnaccounted,

    /// <summary>A released texture had a shared-exponent shadow, no longer copied into.</summary>
    ReleaseDroppedShadow,

    /// <summary>A released depth texture had depth twins, forgotten.</summary>
    ReleaseDroppedTwin,

    /// <summary>A slot-70 view that skips a texture's large levels read a texture of the levels it reads (<see cref="ResidentLevels"/>).</summary>
    ViewResident,

    /// <summary>A texture another one was placed inside kept the levels before it, in a smaller texture its views read (<see cref="GpuTextures.CreateForView(nint, ulong, ResourceDescription*, int)"/>).</summary>
    TextureShrunk,

    /// <summary>A slot-70 view read a texture of the levels that lie before the next texture whose views are held (<see cref="GpuTextures.RoomAt"/>).</summary>
    ViewFitted,

    /// <summary>A slot-70 view of a texture converted once: nothing checked (<see cref="TextureConversion"/>).</summary>
    ViewCheckConverted,

    /// <summary>A CPU write into a guarded page of converted textures, marked written (<see cref="Memory.WriteGuards"/>).</summary>
    ConvertGuardHit,

    /// <summary>A converted texture the self-check read again and found as uploaded.</summary>
    SelfChecked,

    /// <summary>A converted texture the self-check found with new bytes nothing reported (once: suspect; twice: polled).</summary>
    SelfCheckStale,

    /// <summary>A CPU-mapped texture converted once that no guard saw written since its refresh: not read at the frame check.</summary>
    WatchedGuarded,

    /// <summary>A CPU-mapped texture outside XMem pages that write watch saw unwritten since the last frame check: not read.</summary>
    WatchedUnwritten,

    /// <summary>A partial refresh held back to the next frame: the texture was already uploaded in this one (<c>--texture-convert-once</c>).</summary>
    UploadDeferred,

    /// <summary>A slot-70 view past the budget of textures over unmapped memory was remembered at its descriptor (<see cref="DeferredTextureViews"/>).</summary>
    ViewDeferred,

    /// <summary>A deferred view's descriptor was written over its texture once a page under it was mapped.</summary>
    ViewDeferredWritten,

    /// <summary>A deferred view was given up: another texture took its address since, or no texture can be made of it.</summary>
    ViewDeferredDropped,
}
