// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace FiveStar.Loader.Shims.D3D12X.Binding;

/// <summary>
/// The loader's own memory that submissions read, and whether any of it was reused before the submission that read it
/// had finished: the user-data blocks, the ring descriptors behind the CPU-only view heaps, the upload ring of list
/// slot 148 and the copies of constants. <see cref="ReusedEarly"/> must stay 0.
/// </summary>
internal static class CopyLifetimes
{
    /// <summary>Reuses before the reader's fence, over the four kinds.</summary>
    public static long ReusedEarly => UserDataRing.ReusedEarly + DescriptorRing.ReusedEarly + UploadArena.ReusedEarly + ConstantCopies.ReusedEarly;

    /// <summary>"; reused before fence: ..." for the sample line; empty before the device.</summary>
    public static string Summary
    {
        get
        {
            var d3d12x = ShimContext.ActiveRuntime?.D3D12X;

            if (d3d12x is null)
            {
                return string.Empty;
            }

            string ring = d3d12x.Bindings.Ring?.Summary ?? "no user-data ring";
            string descriptors = d3d12x.DescriptorHeaps.ViewRing?.Summary ?? "no descriptor ring";

            return string.Create(CultureInfo.InvariantCulture, $"; reused before fence: {ReusedEarly} (user data {UserDataRing.ReusedEarly}, descriptors {DescriptorRing.ReusedEarly}, upload ring {UploadArena.ReusedEarly}, constants {ConstantCopies.ReusedEarly}); {ring}; {descriptors} ({d3d12x.DescriptorHeaps.PageSummary}); {d3d12x.Uploads.Summary}; {d3d12x.ConstantCopies.Summary}; {SubmissionEpochs.Unproven} submissions dropped unfinished from the epoch table, {OpenRecordings.Abandoned} recordings never submitted; {UserData.Summary}; {IndirectBufferPool.Summary}{IndirectDirect.Summary}{QuadSampleMasks.Summary}");
        }
    }
}
