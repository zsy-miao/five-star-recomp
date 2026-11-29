// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FiveStar.Loader.Loading;

/// <summary>
/// One generated stub: the import it stands for, what it returns, how often it was called, and the first few distinct
/// callers and argument pairs (the two arguments after the first), for the summary at the end of a run.
/// </summary>
internal sealed class UnresolvedStub
{
    /// <summary>Distinct callers and argument pairs kept per stub.</summary>
    public const int Kept = 4;

    private readonly nint[] _callers = new nint[Kept];
    private readonly (nint First, nint Second)[] _arguments = new (nint, nint)[Kept];
    private int _calls;
    private int _callerCount;
    private int _argumentCount;

    public UnresolvedStub(string name, long returnValue, bool notImplemented)
    {
        Name = name;
        ReturnValue = returnValue;
        NotImplemented = notImplemented;
    }

    /// <summary>"module!symbol".</summary>
    public string Name { get; }

    public long ReturnValue { get; }

    /// <summary>A known function deliberately left unimplemented, as opposed to an import nothing resolved.</summary>
    public bool NotImplemented { get; }

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The first distinct return addresses it was called from.</summary>
    public IReadOnlyList<nint> Callers
    {
        get
        {
            lock (_callers)
            {
                return _callers.AsSpan(0, _callerCount).ToArray();
            }
        }
    }

    /// <summary>The first distinct pairs of its second and third integer arguments.</summary>
    public IReadOnlyList<(nint First, nint Second)> Arguments
    {
        get
        {
            lock (_callers)
            {
                return _arguments.AsSpan(0, _argumentCount).ToArray();
            }
        }
    }

    /// <summary>Counts a call, notes its caller and arguments while they are among the first distinct ones, and returns the new count.</summary>
    public int CountCall(nint returnAddress, nint first, nint second)
    {
        lock (_callers)
        {
            if (_callerCount < Kept && Array.IndexOf(_callers, returnAddress, 0, _callerCount) < 0)
            {
                _callers[_callerCount++] = returnAddress;
            }

            if (_argumentCount < Kept && Array.IndexOf(_arguments, (first, second), 0, _argumentCount) < 0)
            {
                _arguments[_argumentCount++] = (first, second);
            }
        }

        return Interlocked.Increment(ref _calls);
    }
}
