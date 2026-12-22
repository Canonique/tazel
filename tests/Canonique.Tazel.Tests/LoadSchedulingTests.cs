// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>--cpu-load-scheduling</c> and <c>--memory-load-scheduling</c>.</summary>
public sealed class LoadSchedulingTests
{
    // A clock that moves only when told; enough for the gate, which reads the time and waits only when it does not fit.
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Load : IMachineLoad
    {
        public double BusyCpus { get; set; }

        public long UsedMemory { get; set; }
    }

    [Fact]
    public void TheOptionsAreRead()
    {
        var flags = Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "//...", "--cpu-load-scheduling", "--memory-load-scheduling"])).Flags;
        Assert.True(flags.CpuLoadScheduling);
        Assert.True(flags.MemoryLoadScheduling);
        Assert.False(Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "//..."])).Flags.CpuLoadScheduling);
    }

    [Fact]
    public void ProcStatAndMeminfoAreRead()
    {
        const string stat = "cpu  100 10 50 800 40 5 5 0 0 0\ncpu0 50 5 25 400 20 2 3 0 0 0\nintr 1 2 3\n";
        Assert.Equal((170UL, 1010UL), MachineLoad.LinuxTimes(stat));
        const string meminfo = "MemTotal:       16000000 kB\nMemFree:         1000000 kB\nMemAvailable:    6000000 kB\n";
        Assert.Equal(10_000_000L * 1024, MachineLoad.LinuxUsed(meminfo));
    }

    [Fact]
    public void TheGateWeighsTheMeasuredLoadAndWhatJustStarted()
    {
        var load = new Load { BusyCpus = 2.5 };
        var clock = new ManualClock();
        var gate = new LoadGate(load, byCpu: true, cpuLimit: 4, byMemory: false, memoryLimit: 0, clock);
        // Nothing runs: one always starts, however busy the machine is.
        load.BusyCpus = 16;
        Assert.True(gate.Fits());
        Assert.True(gate.EnterAsync(CancellationToken.None).IsCompletedSuccessfully);
        load.BusyCpus = 2.5;
        Assert.False(gate.Fits());
        // A second later the first start shows in the load; there is room for one more.
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(gate.Fits());
        load.BusyCpus = 3.5;
        Assert.False(gate.Fits());
        gate.Leave();
        Assert.True(gate.Fits());
    }

    [Fact]
    public async Task AWaitingStartGoesOnWhenTheLoadFalls()
    {
        var load = new Load { UsedMemory = 900 };
        var gate = new LoadGate(load, byCpu: false, cpuLimit: 0, byMemory: true, memoryLimit: 800);
        await gate.EnterAsync(TestContext.Current.CancellationToken);
        var second = gate.EnterAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        load.UsedMemory = 700;
        await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ThisMachineIsMeasured()
    {
        Assert.SkipUnless(MachineLoad.Measurable, "this system's load is not measured");
        using var load = MachineLoad.Start()!;
        await Task.Delay(700, TestContext.Current.CancellationToken);
        Assert.InRange(load.BusyCpus, 0, Environment.ProcessorCount);
        Assert.True(load.UsedMemory > 0);
    }
}
