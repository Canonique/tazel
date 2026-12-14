// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Progmasoft.Tazel.Driver;

/// <summary>What the machine is doing now, as a load-scheduling gate reads it.</summary>
internal interface IMachineLoad
{
    /// <summary>Processors busy on average over the window, 0 to the processor count.</summary>
    double BusyCpus { get; }

    /// <summary>Bytes of memory in use on the machine.</summary>
    long UsedMemory { get; }
}

/// <summary>
/// The measured load of this machine (CLI.md, <c>--cpu-load-scheduling</c> and <c>--memory-load-scheduling</c>): the busy
/// processors averaged over a five-second window, sampled four times a second, and the memory in use. Linux reads
/// <c>/proc/stat</c> and <c>/proc/meminfo</c>, Windows <c>GetSystemTimes</c> and <c>GlobalMemoryStatusEx</c>.
/// </summary>
internal sealed class MachineLoad : IMachineLoad, IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private const int Window = 20;

    private readonly Queue<double> _busy = new();
    private readonly System.Threading.Lock _gate = new();
    private readonly Timer _timer;
    private (ulong Busy, ulong Total)? _last;
    private long _used;

    private MachineLoad()
    {
        Sample();
        _timer = new Timer(_ => Sample(), null, Interval, Interval);
    }

    /// <summary>Whether this system's load can be measured.</summary>
    public static bool Measurable => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    /// <summary>A monitor of this machine; null where its load is not measured.</summary>
    public static MachineLoad? Start() => Measurable ? new MachineLoad() : null;

    public double BusyCpus
    {
        get
        {
            lock (_gate)
            {
                return _busy.Count == 0 ? 0 : _busy.Average() * Environment.ProcessorCount;
            }
        }
    }

    public long UsedMemory => Interlocked.Read(ref _used);

    public void Dispose() => _timer.Dispose();

    private void Sample()
    {
        try
        {
            var times = OperatingSystem.IsLinux() ? LinuxTimes(File.ReadAllText("/proc/stat")) : WindowsTimes();
            Interlocked.Exchange(ref _used, OperatingSystem.IsLinux() ? LinuxUsed(File.ReadAllText("/proc/meminfo")) : WindowsUsed());
            lock (_gate)
            {
                if (_last is { } last && times.Total > last.Total)
                {
                    _busy.Enqueue((double)(times.Busy - last.Busy) / (times.Total - last.Total));
                    while (_busy.Count > Window)
                    {
                        _busy.Dequeue();
                    }
                }

                _last = times;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException)
        {
            // A sample missed is a sample: the window keeps the others.
        }
    }

    /// <summary>The busy and total jiffies of the first line of <c>/proc/stat</c>: idle and iowait are not busy.</summary>
    internal static (ulong Busy, ulong Total) LinuxTimes(string stat)
    {
        ArgumentNullException.ThrowIfNull(stat);
        var line = stat.Split('\n').First(l => l.StartsWith("cpu ", StringComparison.Ordinal));
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(field => ulong.Parse(field, CultureInfo.InvariantCulture)).ToArray();
        // user nice system idle iowait irq softirq steal; guest time is already in user and nice.
        var total = fields.Take(8).Aggregate(0UL, (sum, value) => sum + value);
        var idle = fields[3] + (fields.Length > 4 ? fields[4] : 0);
        return (total - idle, total);
    }

    /// <summary>The memory in use from <c>/proc/meminfo</c>: MemTotal less MemAvailable, in bytes.</summary>
    internal static long LinuxUsed(string meminfo)
    {
        ArgumentNullException.ThrowIfNull(meminfo);
        long Kib(string name) => long.Parse(meminfo.Split('\n').First(line => line.StartsWith(name + ":", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);
        return (Kib("MemTotal") - Kib("MemAvailable")) * 1024;
    }

    private static (ulong Busy, ulong Total) WindowsTimes()
    {
        // Kernel time includes idle time.
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            throw new IOException($"GetSystemTimes failed ({Marshal.GetLastPInvokeError()})");
        }

        var total = kernel + user;
        return (total - idle, total);
    }

    private static long WindowsUsed()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(status) ? (long)(status.TotalPhysical - status.AvailablePhysical) : 0;
    }

    // MEMORYSTATUSEX, passed as a pointer: a class with sequential layout is marshaled in and out as one.
    [StructLayout(LayoutKind.Sequential)]
    private sealed class MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus status);
}

/// <summary>
/// The gate of load scheduling: a local action starts when the measured load leaves room for it, the actions started in
/// the last second counted as busy since the load has not shown them yet. With nothing running, one always starts, so a
/// busy machine slows a build and never stops it.
/// </summary>
internal sealed class LoadGate(IMachineLoad load, bool byCpu, double cpuLimit, bool byMemory, long memoryLimit, TimeProvider? clock = null)
{
    private static readonly TimeSpan Recent = TimeSpan.FromSeconds(1);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Queue<DateTimeOffset> _started = new();
    private readonly System.Threading.Lock _gate = new();
    private int _running;

    /// <summary>Whether an action may start now.</summary>
    public bool Fits()
    {
        lock (_gate)
        {
            return FitsNow(_clock.GetUtcNow());
        }
    }

    // Under the lock: forgets the starts the load shows by now, then weighs the rest.
    private bool FitsNow(DateTimeOffset now)
    {
        while (_started.Count > 0 && now - _started.Peek() > Recent)
        {
            _started.Dequeue();
        }

        return _running == 0 ||
               ((!byCpu || load.BusyCpus + _started.Count + 1 <= cpuLimit) && (!byMemory || load.UsedMemory < memoryLimit));
    }

    /// <summary>Waits until an action may start, then counts it as running; the check and the count are one step.</summary>
    public async Task EnterAsync(CancellationToken cancel)
    {
        while (true)
        {
            lock (_gate)
            {
                var now = _clock.GetUtcNow();
                if (FitsNow(now))
                {
                    _running++;
                    _started.Enqueue(now);
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), _clock, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Counts an action as ended.</summary>
    public void Leave()
    {
        lock (_gate)
        {
            _running--;
        }
    }
}
