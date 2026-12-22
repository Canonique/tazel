// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Common;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary><c>--io-priority</c>.</summary>
[Collection("environment")]
public sealed class IoPriorityTests
{
    [Fact]
    public void TheOptionIsRead()
    {
        Assert.Equal(IoPriorityLevel.Normal, Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "//..."])).Flags.IoPriority);
        Assert.Equal(IoPriorityLevel.Low, Assert.IsType<TestCommand>(CommandLine.Parse(["test", "//...", "--io-priority=low"])).Flags.IoPriority);
        Assert.Equal(IoPriorityLevel.Idle, Assert.IsType<BuildCommand>(CommandLine.Parse(["build", "//...", "--io-priority", "idle"])).Flags.IoPriority);
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["build", "//...", "--io-priority=lowest"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["clean", "--io-priority=low"]));
    }

    [Fact]
    public void TheLinuxValuesAreTheClassAndItsLevel()
    {
        Assert.Equal(0, IoPriority.LinuxValue(IoPriorityLevel.Normal));
        Assert.Equal((2 << 13) | 7, IoPriority.LinuxValue(IoPriorityLevel.Low));
        Assert.Equal(3 << 13, IoPriority.LinuxValue(IoPriorityLevel.Idle));
    }

    [Fact]
    public async Task AProgramTazelStartsInheritsIt()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Host.Which("ionice") is not null, "ionice on Linux shows the priority");
        var environment = new Dictionary<string, string> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin" };
        try
        {
            Assert.Null(IoPriority.Apply(IoPriorityLevel.Low));
            var low = await Processes.RunAsync(["sh", "-c", "ionice -p $$"], Environment.CurrentDirectory, environment, null,
                TestContext.Current.CancellationToken);
            Assert.Equal("best-effort: prio 7", low.Output.Trim());

            Assert.Null(IoPriority.Apply(IoPriorityLevel.Idle));
            var idle = await Processes.RunAsync(["sh", "-c", "ionice -p $$"], Environment.CurrentDirectory, environment, null,
                TestContext.Current.CancellationToken);
            Assert.Equal("idle", idle.Output.Trim());
        }
        finally
        {
            Assert.Null(IoPriority.Apply(IoPriorityLevel.Normal));
        }

        var normal = await Processes.RunAsync(["sh", "-c", "ionice -p $$"], Environment.CurrentDirectory, environment, null,
            TestContext.Current.CancellationToken);
        Assert.StartsWith("none", normal.Output.Trim(), StringComparison.Ordinal);
    }
}
