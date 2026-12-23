// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Canonique.Tazel.PluginHost;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The list of trusted plugins when it is damaged or cannot be written, and the commands that read it.</summary>
public sealed class PluginTrustStoreTests : IDisposable
{
    private static readonly string Sha = new('a', 64);

    private readonly TemporaryModule _work = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);

    public void Dispose() => _work.Dispose();

    private string Store => Path.Combine(_work.Root, "trusted-plugins.txt");

    [Fact]
    public async Task TheCommandsSayWhenNothingIsTrusted()
    {
        using var store = PluginTrust.UseStore(Store);

        var (listed, list) = await _work.TazelAsync(".", "plugins", "trusted");
        var (removed, untrust) = await _work.TazelAsync(".", "plugins", "untrust", "com.example.nothing");

        Assert.Equal(0, listed);
        Assert.Contains("no plugin is trusted; tazel plugins trust <archive> trusts one", list, StringComparison.Ordinal);
        Assert.Equal(1, removed);
        Assert.Contains("no trusted plugin is com.example.nothing", untrust, StringComparison.Ordinal);
        Assert.False(File.Exists(Store));
    }

    [Fact]
    public async Task UntrustingRemovesThePluginAndSaysWhich()
    {
        using var store = PluginTrust.UseStore(Store);
        await File.WriteAllTextAsync(Store, $"{Sha} com.example.greeter 1.0.0 run-programs\n", TestContext.Current.CancellationToken);

        var (status, output) = await _work.TazelAsync(".", "plugins", "untrust", "com.example.greeter");

        Assert.Equal(0, status);
        Assert.Contains($"stopped trusting com.example.greeter 1.0.0 ({Sha[..16]})", output, StringComparison.Ordinal);
        Assert.Empty(PluginTrust.List());
    }

    [Theory]
    [InlineData("twice", ":2: the archive ")]
    [InlineData("large", " is over 1 MiB, which no list of trusted plugins is")]
    [InlineData("locked", " cannot be read, so no plugin is trusted: ")]
    public void AListThatCannotBeTakenWholeTrustsNothing(string damage, string said)
    {
        Assert.SkipWhen(damage == "locked" && (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess),
            "needs a file its owner may not read");
        var line = $"{Sha} com.example.greeter 1.0.0\n";
        File.WriteAllText(Store, damage switch
        {
            "twice" => line + line,
            "large" => line + new string('#', 1024 * 1024),
            _ => line,
        });
        if (damage == "locked" && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Store, UnixFileMode.None);
        }

        using var store = PluginTrust.UseStore(Store);

        var error = Assert.Throws<PluginTrustException>(() => PluginTrust.List());

        Assert.StartsWith(Store, error.Message, StringComparison.Ordinal);
        Assert.Contains(said, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AListThatCannotBeWrittenSaysSoAndLeavesNothing()
    {
        var parent = Path.Combine(_work.Root, "a-file");
        File.WriteAllText(parent, "not a directory");
        var file = Path.Combine(parent, "trusted-plugins.txt");
        using var store = PluginTrust.UseStore(file);

        var error = Assert.Throws<PluginTrustException>(() => PluginTrust.Trust(
            new TrustedPlugin(Sha, "com.example.greeter", "1.0.0", PluginCapabilities.None)));

        Assert.StartsWith($"{file} cannot be written: ", error.Message, StringComparison.Ordinal);
        Assert.Equal("not a directory", File.ReadAllText(parent));
    }

    [Fact]
    public void AListWhosePlaceIsTakenByADirectoryLeavesNoPartialFile()
    {
        var file = Path.Combine(_work.Root, "store", "trusted-plugins.txt");
        Directory.CreateDirectory(Path.Combine(file, "mine"));
        using var store = PluginTrust.UseStore(file);

        var error = Assert.Throws<PluginTrustException>(() => PluginTrust.Trust(
            new TrustedPlugin(Sha, "com.example.greeter", "1.0.0", PluginCapabilities.None)));

        Assert.StartsWith($"{file} cannot be written: ", error.Message, StringComparison.Ordinal);
        Assert.Equal([file], Directory.GetFileSystemEntries(Path.GetDirectoryName(file)!));
        Assert.True(Directory.Exists(Path.Combine(file, "mine")));
    }
}
