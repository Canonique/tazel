// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Dsl.Options;
using Xunit;

namespace Canonique.Tazel.Tests;

public sealed class DslOptionsBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tazel-opt-cov-{Guid.NewGuid():N}");

    public DslOptionsBranchCoverageTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    [Fact]
    public void ExceptionsParseOverloadsFindAndValidOptionsCoverBranches()
    {
        Assert.NotNull(new TazelOptionsException());
        Assert.Equal("m", new TazelOptionsException("m").Message);
        Assert.Equal("m", new TazelOptionsException("m", new InvalidOperationException()).Message);

        var parsed = TazelOptionsFile.Parse(
            """
            sandboxing-with-microvm: true;
            microvm-network: false;
            microvm-memory: "auto";
            microvm-cpus: 4;
            platform: linux-amd64;
            trash-max-age: 14;
            trash-max-size: 2048;
            dotnet-settings: [ "GCHeapHardLimit=512M" ]
            """,
            "tazel_options.txt",
            Path.Combine(_root, "tazel_options.txt"),
            Platform.LinuxAmd64);
        Assert.True(parsed.SandboxingWithMicroVM);
        Assert.False(parsed.MicroVMNetwork);
        Assert.Equal(Allocation.Auto, parsed.MicroVMMemory);
        Assert.Equal(4, parsed.MicroVMCpus.Amount);
        Assert.Equal(Platform.LinuxAmd64, parsed.Platform);
        Assert.Equal(14, parsed.TrashMaxAgeDays);
        Assert.Equal(2048, parsed.TrashMaxSizeMiB);
        Assert.Single(parsed.DotnetSettings);

        // Find skips directories named tazel_options.txt and finds real files
        var sub = Path.Combine(_root, "sub");
        Directory.CreateDirectory(Path.Combine(sub, "tazel_options.txt"));
        var rootFile = Path.Combine(_root, "tazel_options.txt");
        File.WriteAllText(rootFile, "microvm-cpus: 2;\n");
        var found = TazelOptionsFile.Find(sub);
        Assert.Contains(rootFile, found);
    }

    [Theory]
    [InlineData("platfrm: linux-amd64;", "is not an option")]
    [InlineData("zzzz-unknown: true;", "is not an option")]
    [InlineData("microvm-cpus: 2; microvm-cpus: 4;", "is set twice")]
    [InlineData("platform:", "expected a value for platform")]
    [InlineData("microvm-memory:", "expected a value for microvm-memory")]
    [InlineData("microvm-cpus:", "expected a value for microvm-cpus")]
    [InlineData("microvm-network:", "expected a value for microvm-network")]
    [InlineData("platform linux-amd64;", "expected ':'")]
    [InlineData("microvm-cpus: 2 microvm-network: false;", "expected ';'")]
    [InlineData("sandboxing-with-microvm: maybe;", "expected true or false")]
    [InlineData("microvm-memory: \"manual\";", "only string here is \"auto\"")]
    [InlineData("microvm-memory: 0123;", "expected a number")]
    [InlineData("microvm-memory: 10;", "outside 256 to 1048576")]
    [InlineData("microvm-memory: 2000000;", "outside 256 to 1048576")]
    [InlineData("trash-max-age: abc;", "not a whole number")]
    [InlineData("trash-max-size: 99999999;", "not a whole number")]
    [InlineData("platform: linux-amd6;", "is not a platform")]
    [InlineData("platform: zzzz-plat;", "is not a platform")]
    [InlineData("dotnet-settings: [ \"bad=1\" ];", "is not a .NET setting")]
    [InlineData("dotnet-settings: [ \"GCHeapHardLimit=512M\"", "ends with ]")]
    [InlineData("dotnet-settings: [ 123 ];", "ends with ]")]
    public void InvalidOptionsSyntaxAndValuesThrowTazelOptionsException(string text, string expected)
    {
        var error = Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Parse(text));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LayeredRefusesUserOnlyOptionsInProjectOrLocalLayer()
    {
        File.WriteAllText(Path.Combine(_root, "tazel_options.txt"), "trash-max-age: 7;\n");
        var error = Assert.Throws<TazelOptionsException>(() => TazelOptionsFile.Effective(_root));
        Assert.Contains("only the user's own", error.Message, StringComparison.Ordinal);
    }
}
