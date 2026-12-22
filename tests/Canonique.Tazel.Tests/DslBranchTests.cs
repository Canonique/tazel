// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using Canonique.Tazel.Dsl;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Module.Prelude;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The corners of the DSL's own types that no project file reaches.</summary>
public sealed class DslBranchTests
{
    [Theory]
    [InlineData(0, true, true, false, true, false, false)]
    [InlineData(-1, false, false, false, true, true, true)]
    [InlineData(1, false, true, true, false, false, false)]
    public void EachComparisonAdmitsItsVersions(
        int offset, bool exactly, bool atLeast, bool greaterThan, bool atMost, bool lessThan, bool outsideBetween)
    {
        var version = new Version(1, 2 + offset, 0);
        Assert.Equal(exactly, TazelVersion.Exactly(1, 2).Admits(version));
        Assert.Equal(atLeast, TazelVersion.AtLeast(1, 2).Admits(version));
        Assert.Equal(greaterThan, TazelVersion.GreaterThan(1, 2).Admits(version));
        Assert.Equal(atMost, TazelVersion.AtMost(1, 2).Admits(version));
        Assert.Equal(lessThan, TazelVersion.LessThan(1, 2).Admits(version));
        Assert.Equal(!outsideBetween, TazelVersion.Between(1, 2, 1, 3).Admits(version));
    }

    [Fact]
    public void BetweenAdmitsNothingAboveItsUpperBound() =>
        Assert.False(TazelVersion.Between(1, 0, 1, 2).Admits(new Version(1, 3)));

    [Fact]
    public void EachComparisonSaysWhatItAdmits()
    {
        Assert.Equal("exactly 1.2.0", TazelVersion.Exactly(1, 2).ToString());
        Assert.Equal("1.2.0 or later", TazelVersion.AtLeast(1, 2).ToString());
        Assert.Equal("later than 1.2.0", TazelVersion.GreaterThan(1, 2).ToString());
        Assert.Equal("1.2.0 or earlier", TazelVersion.AtMost(1, 2).ToString());
        Assert.Equal("earlier than 1.2.0", TazelVersion.LessThan(1, 2).ToString());
        Assert.Equal("1.2.0 to 1.3.0", TazelVersion.Between(1, 2, 1, 3).ToString());
    }

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(0, 0, -1)]
    public void AVersionHasNoNegativePart(int major, int minor, int patch) =>
        Assert.Contains("no negative parts", Assert.Throws<DslException>(() => TazelVersion.AtLeast(major, minor, patch)).Message,
            StringComparison.Ordinal);

    [Fact]
    public void BetweenRefusesBoundsTheWrongWayRound() =>
        Assert.Contains("comes before", Assert.Throws<DslException>(() => TazelVersion.Between(2, 0, 1, 0)).Message,
            StringComparison.Ordinal);

    [Fact]
    public void AFilePatternShowsItsPathQuotedOrItsGlob()
    {
        Assert.Equal("\"src/main.c\"", ((FilePattern)"src/main.c").ToString());
        var glob = new Glob("src/**/*.c");
        Assert.Equal(glob.ToString(), ((FilePattern)glob).ToString());
    }

    [Fact]
    public void ANullPlatformIsRefused() =>
        Assert.Throws<ArgumentNullException>(() => ((Platform)null!).Name());

    [Theory]
    [InlineData("https://cache.example.com", true)]
    [InlineData("http://127.0.0.1:9090", true)]
    [InlineData("http://cache.example.com", false)]
    [InlineData("ftp://cache.example.com", false)]
    [InlineData("not a url", false)]
    public void ARemoteIsHttpsOrALoopbackHttp(string url, bool taken)
    {
        if (taken)
        {
            Assert.Equal(new Uri(url), Remote.From(url, new()).Url);
        }
        else
        {
            Assert.Throws<DslException>(() => Remote.From(url, new()));
        }
    }

    [Fact]
    public void TargetsAndToolchainsAreDeclaredInABuildFileWithTheirSettings()
    {
        Assert.Throws<DslException>(() => Declarations.Current);
        using (Declarations.Enter(new DeclarationScope("pkg", "pkg/BUILD.csx")))
        {
            Assert.Contains("needs its settings",
                Assert.Throws<DslException>(() => Declarations.Declare(Family.CC, TargetKind.Executable, "app", null!, "pkg/BUILD.csx", 3)).Message,
                StringComparison.Ordinal);
            Assert.Contains("the toolchain 'cc' needs its settings",
                Assert.Throws<DslException>(() => Declarations.DeclareToolchain(Family.CC, "cc", null!, "pkg/BUILD.csx", 4)).Message,
                StringComparison.Ordinal);
        }
    }
}
