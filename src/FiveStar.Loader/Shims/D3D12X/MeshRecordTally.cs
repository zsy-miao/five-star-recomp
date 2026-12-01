// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace FiveStar.Loader.Shims.D3D12X;

/// <summary>
/// The mesh records of one pipeline run one way (<see cref="MeshRecordCensus"/>), by their second and third counts.
/// Counters are atomic; the examples may tear between two threads (a diagnostic).
/// </summary>
internal sealed class MeshRecordTally
{
    private (uint X, uint Y, uint Z) _zero;
    private (uint X, uint Y, uint Z) _above;

    /// <summary>ExecuteIndirects counted.</summary>
    public long Calls;

    /// <summary>Records read.</summary>
    public long Records;

    /// <summary>Records (x, 1, 1) with x above 0.</summary>
    public long Plain;

    /// <summary>Records whose first count is 0: they run nothing anywhere.</summary>
    public long Empty;

    /// <summary>Records with x above 0 and a second or third count of 0: nothing on the desktop, x groups on the console.</summary>
    public long Zero;

    /// <summary>Records with x above 0, no count of 0 and a second or third count above 1: multiplied on the desktop.</summary>
    public long Above;

    /// <summary>One record's three counts.</summary>
    public void Add(uint x, uint y, uint z)
    {
        Interlocked.Increment(ref Records);

        if (x == 0)
        {
            Interlocked.Increment(ref Empty);
        }
        else if (y == 0 || z == 0)
        {
            _zero = (x, y, z);
            Interlocked.Increment(ref Zero);
        }
        else if (y > 1 || z > 1)
        {
            _above = (x, y, z);
            Interlocked.Increment(ref Above);
        }
        else
        {
            Interlocked.Increment(ref Plain);
        }
    }

    /// <summary>"N calls, R records: ..." with the last record seen of each odd kind.</summary>
    public string Describe()
    {
        string text = string.Create(
            CultureInfo.InvariantCulture,
            $"{Interlocked.Read(ref Calls)} calls, {Interlocked.Read(ref Records)} records: {Interlocked.Read(ref Plain)} (x, 1, 1), {Interlocked.Read(ref Empty)} with x = 0, {Interlocked.Read(ref Zero)} with a second or third count of 0, {Interlocked.Read(ref Above)} with one above 1");

        if (Interlocked.Read(ref Zero) > 0)
        {
            text += string.Create(CultureInfo.InvariantCulture, $", last ({_zero.X}, {_zero.Y}, {_zero.Z})");
        }

        if (Interlocked.Read(ref Above) > 0)
        {
            text += string.Create(CultureInfo.InvariantCulture, $", last above ({_above.X}, {_above.Y}, {_above.Z})");
        }

        return text;
    }
}
