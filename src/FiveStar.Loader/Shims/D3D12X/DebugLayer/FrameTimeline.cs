// Copyright (c) 2026 Five Star Recomp contributors.
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FiveStar.Loader.Shims.D3D12X.DebugLayer;

/// <summary>
/// <c>--frame-timeline &lt;file&gt;[@&lt;present&gt;[:&lt;frames&gt;]]</c>: from the present numbered present for frames presents,
/// a Chrome trace-event file (Perfetto, chrome://tracing) of where the frame waits. One track per desktop queue with each
/// timed pass of the executed lists (<see cref="GpuTimings"/>, on the CPU clock; "(memory wait)" is the queue between two
/// segments of a list), the queue waits and signals as they are enqueued, and the watched memory waits from enqueue to
/// release; one track per CPU thread with our blocks (<see cref="Span"/>). Events go to a fixed ring while the window is
/// open; the file is written once the GPU passes of the window are read, <see cref="WriteAfter"/> presents later.
/// </summary>
internal static class FrameTimeline
{
    /// <summary>Presents after the window before the file is written: the GPU passes are read about 50 ms after they ran.</summary>
    public const int WriteAfter = 30;

    /// <summary>Presents between the screen match and the window: the scene settles (about a second at 30 frames a second).</summary>
    public const int Settle = 30;

    private const int Capacity = 1 << 20;

    /// <summary>The shortest CPU span kept: a hundred-thousandth of a second (10 µs).</summary>
    private const long ShortestSpan = 100_000;

    private const double MicrosecondsPerSecond = 1_000_000.0;
    private const int GpuProcess = 2;
    private const int CpuProcess = 1;

    private static readonly Event[] Events = new Event[Capacity];
    private static readonly Dictionary<int, string> ThreadNames = [];
    private static readonly Dictionary<int, List<ulong>> PendingWaits = [];
    private static readonly Lock Gate = new();

    [ThreadStatic]
    private static long _last;

    private static string? _path;
    private static string? _screen;
    private static bool _screenSeen;
    private static long _start;
    private static int _frames;
    private static long _opened;
    private static long _closed = long.MaxValue;
    private static int _count;
    private static int _written;

    /// <summary>Whether CPU events are taken now (the window is open).</summary>
    public static bool Open { get; private set; }

    /// <summary>
    /// The file, the first present of the window and its length in presents; with <paramref name="screen"/> the window
    /// starts <see cref="Settle"/> presents after the input script matched that screen instead.
    /// </summary>
    public static void Enable(string path, long present, int frames, string? screen = null)
    {
        _path = path;
        _start = present;
        _frames = Math.Max(1, frames);
        _screen = screen;
    }

    /// <summary>The input script matched screen <paramref name="name"/>: a window waiting for it starts soon.</summary>
    public static void ScreenSeen(string name)
    {
        if (_screen == name)
        {
            _screenSeen = true;
        }
    }

    /// <summary>At every PresentX with the presents so far: opens and closes the window and writes the file after it.</summary>
    public static void Presented(long presents)
    {
        if (_path is null)
        {
            return;
        }

        if (_screen is not null && _start == 0)
        {
            if (!_screenSeen)
            {
                return;
            }

            _start = presents + Settle;
        }

        if (presents == _start && !Open && _opened == 0)
        {
            _opened = Stopwatch.GetTimestamp();
            Open = true;
        }
        else if (presents == _start + _frames && Open)
        {
            _closed = Stopwatch.GetTimestamp();
            Open = false;
        }
        else if (presents >= _start + _frames + WriteAfter && _opened != 0 && Interlocked.Exchange(ref _written, 1) == 0)
        {
            ThreadPool.QueueUserWorkItem(static _ => Write());
        }
    }

    /// <summary>A start mark for <see cref="Span"/>; 0 when the window is closed.</summary>
    [HotPath]
    public static long Begin()
    {
        if (!Open)
        {
            return 0;
        }

        return Stopwatch.GetTimestamp();
    }

    /// <summary>A block of this thread from <paramref name="begin"/> to now, named <paramref name="name"/>.</summary>
    [HotPath]
    public static void Span(long begin, string name, long arg = 0)
    {
        long end = Stopwatch.GetTimestamp();

        // Under 10 µs is no link of the chain: left out, so the ring holds the frames.
        if (begin != 0 && end - begin >= Stopwatch.Frequency / ShortestSpan)
        {
            Add(new Event('X', CpuProcess, Thread(), begin, end, name, arg));
        }
    }

    /// <summary>A moment on this thread's track, with a value.</summary>
    public static void Moment(string name, long arg)
    {
        if (Open)
        {
            long now = Stopwatch.GetTimestamp();
            Add(new Event('i', CpuProcess, Thread(), now, now, name, arg));
        }
    }

    /// <summary>Microseconds since this thread's last call (0 the first time), for the gap between its submissions.</summary>
    public static long SinceLast()
    {
        long now = Stopwatch.GetTimestamp();
        long last = _last;
        _last = now;

        if (last == 0)
        {
            return 0;
        }

        return Microseconds(now - last);
    }

    /// <summary>Stopwatch ticks in whole microseconds.</summary>
    public static long Microseconds(long ticks)
    {
        return (long)(ticks * MicrosecondsPerSecond / Stopwatch.Frequency);
    }

    /// <summary>A moment on <paramref name="queue"/>'s track (a wait or signal enqueued), with a value such as a fence value or ticket.</summary>
    [HotPath]
    public static void QueueEvent(int queue, string name, long arg)
    {
        if (Open)
        {
            long now = Stopwatch.GetTimestamp();
            Add(new Event('i', GpuProcess, queue, now, now, name, arg));
        }
    }

    /// <summary>A watched memory wait enqueued on <paramref name="queue"/> at <paramref name="ticket"/> (<see cref="WaitReleased"/> ends it).</summary>
    public static void WaitEnqueued(int queue, ulong ticket)
    {
        if (Open)
        {
            long now = Stopwatch.GetTimestamp();
            Add(new Event('b', GpuProcess, queue, now, now, "watched wait", (long)ticket));

            lock (Gate)
            {
                if (!PendingWaits.TryGetValue(queue, out var pending))
                {
                    PendingWaits[queue] = pending = [];
                }

                pending.Add(ticket);
            }
        }
    }

    /// <summary>The watched waits of <paramref name="queue"/> up to <paramref name="ticket"/> released (the watcher signalled).</summary>
    public static void WaitReleased(int queue, ulong ticket)
    {
        if (_opened != 0 && Volatile.Read(ref _written) == 0)
        {
            long now = Stopwatch.GetTimestamp();

            lock (Gate)
            {
                if (!PendingWaits.TryGetValue(queue, out var pending))
                {
                    return;
                }

                foreach (ulong released in pending.Where(waiting => waiting <= ticket))
                {
                    Add(new Event('e', GpuProcess, queue, now, now, "watched wait", (long)released));
                }

                pending.RemoveAll(waiting => waiting <= ticket);
            }
        }
    }

    /// <summary>A timed pass that ran on <paramref name="queue"/> from <paramref name="begin"/> to <paramref name="end"/> (CPU ticks): kept when inside the window.</summary>
    public static void Pass(int queue, long begin, long end, string name, long works)
    {
        Add(new Event('X', GpuProcess, queue, begin, end, name, works));
    }

    /// <summary>Whether a GPU pass from <paramref name="begin"/> to <paramref name="end"/> (CPU ticks) falls in the window and the file is not written yet.</summary>
    public static bool Wants(long begin, long end)
    {
        return _opened != 0 && Volatile.Read(ref _written) == 0 && end >= _opened && begin <= _closed;
    }

    private static int Thread()
    {
        int id = Environment.CurrentManagedThreadId;

        lock (Gate)
        {
            if (!ThreadNames.ContainsKey(id))
            {
                ThreadNames[id] = System.Threading.Thread.CurrentThread.Name ?? $"{Diagnostics.ThreadStacks.Name(Native.Kernel32.GetCurrentThreadId())} ({id})";
            }
        }

        return id;
    }

    private static void Add(in Event entry)
    {
        int index = Interlocked.Increment(ref _count) - 1;

        if (index < Capacity)
        {
            Events[index] = entry;
        }
    }

    /// <summary>The trace-event file: times in microseconds from the window's start.</summary>
    private static void Write()
    {
        try
        {
            int count = Math.Min(Volatile.Read(ref _count), Capacity);
            var text = new StringBuilder("{\"displayTimeUnit\":\"ms\",\"traceEvents\":[\n");
            text.Append(CultureInfo.InvariantCulture, $"{{\"ph\":\"M\",\"pid\":{GpuProcess},\"name\":\"process_name\",\"args\":{{\"name\":\"GPU queues\"}}}},\n");
            text.Append(CultureInfo.InvariantCulture, $"{{\"ph\":\"M\",\"pid\":{CpuProcess},\"name\":\"process_name\",\"args\":{{\"name\":\"CPU threads\"}}}},\n");

            lock (Gate)
            {
                foreach (var (id, name) in ThreadNames)
                {
                    text.Append(CultureInfo.InvariantCulture, $"{{\"ph\":\"M\",\"pid\":{CpuProcess},\"tid\":{id},\"name\":\"thread_name\",\"args\":{{\"name\":\"{Escape(name)}\"}}}},\n");
                }
            }

            foreach (int queue in Events.Take(count).Where(entry => entry.Process == GpuProcess).Select(entry => entry.Track).Distinct())
            {
                text.Append(CultureInfo.InvariantCulture, $"{{\"ph\":\"M\",\"pid\":{GpuProcess},\"tid\":{queue},\"name\":\"thread_name\",\"args\":{{\"name\":\"queue #{queue}\"}}}},\n");
            }

            for (int i = 0; i < count; i++)
            {
                Append(text, Events[i]);
            }

            text.Append(CultureInfo.InvariantCulture, $"{{\"ph\":\"i\",\"s\":\"g\",\"pid\":{CpuProcess},\"tid\":0,\"ts\":{Micro(_closed)},\"name\":\"window end\"}}\n]}}\n");
            File.WriteAllText(_path!, text.ToString());
            ShimContext.Runtime.Log.Info($"  [frame timeline] {count} events of presents {_start} to {_start + _frames} written to {_path}");
        }
        catch (IOException exception)
        {
            ShimContext.Runtime.Log.Warn($"  [frame timeline] not written: {exception.Message}");
        }
    }

    private static void Append(StringBuilder text, in Event entry)
    {
        string common = string.Create(CultureInfo.InvariantCulture, $"\"pid\":{entry.Process},\"tid\":{entry.Track},\"ts\":{Micro(entry.Begin)},\"name\":\"{Escape(entry.Name)}\"");

        if (entry.Phase == 'X')
        {
            text.Append(CultureInfo.InvariantCulture, $"{{\"ph\":\"X\",{common},\"dur\":{Duration(entry)},\"args\":{{\"n\":{entry.Arg}}}}},\n");
        }
        else if (entry.Phase == 'i')
        {
            text.Append(CultureInfo.InvariantCulture, $"{{\"ph\":\"i\",\"s\":\"t\",{common},\"args\":{{\"value\":{entry.Arg}}}}},\n");
        }
        else
        {
            text.Append(CultureInfo.InvariantCulture, $"{{\"ph\":\"{entry.Phase}\",\"cat\":\"wait\",\"id\":\"{entry.Track}.{entry.Arg}\",{common}}},\n");
        }
    }

    private static string Micro(long ticks)
    {
        return ((ticks - _opened) * MicrosecondsPerSecond / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);
    }

    private static string Duration(in Event entry)
    {
        return ((entry.End - entry.Begin) * MicrosecondsPerSecond / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);
    }

    private static string Escape(string text)
    {
        return text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    /// <summary>One event: a span (X), a moment (i) or the begin (b) or end (e) of a wait, on a track of a process.</summary>
    private readonly record struct Event(char Phase, int Process, int Track, long Begin, long End, string Name, long Arg);
}
