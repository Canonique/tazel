// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Runtime;
using Canonique.Tazel.Runtime;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class RuntimeDotnetBranchCoverageTests
{
    [Fact]
    public void DotnetSettingsCoversParsingErrorsEffectiveAndGet()
    {
        Assert.NotNull(new DotnetSettingsException());
        Assert.Equal("m", new DotnetSettingsException("m").Message);
        Assert.Equal("m", new DotnetSettingsException("m", new InvalidOperationException()).Message);

        Assert.Equal(512UL * 1024 * 1024, DotnetSettings.Parse("GCHeapHardLimit=512M", "cli").Value);
        Assert.Equal(1024UL, DotnetSettings.Parse("GCHeapHardLimit=1K", "cli").Value);
        Assert.Equal(100UL, DotnetSettings.Parse("GCHeapHardLimit=100B", "cli").Value);
        Assert.Equal(2UL * 1024 * 1024 * 1024, DotnetSettings.Parse("GCHeapHardLimit=2G", "cli").Value);
        Assert.Equal(1UL * 1024 * 1024 * 1024 * 1024, DotnetSettings.Parse("GCHeapHardLimit=1T", "cli").Value);
        Assert.Equal(50UL, DotnetSettings.Parse("GCHeapHardLimitPercent=50", "cli").Value);
        Assert.Equal(GCLatencyMode.Batch, DotnetSettings.Parse("GCSettings.LatencyMode=Batch", "cli").Value);
        Assert.Equal(4, DotnetSettings.Parse("ThreadPool.MinWorkerThreads=4", "cli").Value);

        Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Parse("noequals", "cli"));
        Assert.Contains("did you mean GCHeapHardLimit?", Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Parse("GCHeapHardLimt=1M", "cli")).Message, StringComparison.Ordinal);
        Assert.Contains("lists the thirteen", Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Parse("ZzzzUnknown=1", "cli")).Message, StringComparison.Ordinal);
        Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Parse("GCHeapHardLimit=abc", "cli"));
        Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Parse("GCHeapHardLimitPercent=0", "cli"));
        Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Parse("GCHeapHardLimitPercent=101", "cli"));
        Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Parse("ThreadPool.MinWorkerThreads=0", "cli"));
        Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Parse("GCSettings.LatencyMode=Invalid", "cli"));

        var fromFile = new[] { DotnetSettings.Parse("GCHeapHardLimit=256M", "file") };
        var fromCli = new[] { DotnetSettings.Parse("GCHeapHardLimit=512M", "cli") };
        var eff = DotnetSettings.Effective(fromFile, fromCli);
        Assert.Equal(512UL * 1024 * 1024, eff["GCHeapHardLimit"].Value);

        // Get for unknown name throws; specific names return values
        Assert.Throws<DotnetSettingsException>(() => DotnetSettings.Get("all"));
        Assert.NotEmpty(DotnetSettings.Get("GCSettings.LatencyMode"));
        Assert.NotEmpty(DotnetSettings.Get("ThreadPool.MinWorkerThreads"));
        Assert.NotEmpty(DotnetSettings.Get("GCHeapHardLimit"));
    }
}
