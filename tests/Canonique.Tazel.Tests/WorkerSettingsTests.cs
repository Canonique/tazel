// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Worker;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The settings of <c>tazel ferme worker</c>.</summary>
[Collection("environment")]
public sealed class WorkerSettingsTests : IDisposable
{
    private const string Needed = "server=grpcs://ferme.example.com:8980 token-file=/t";

    private readonly string _root = Directory.CreateTempSubdirectory("tazel-worker-settings-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static WorkerSettings From(string settings, int processors = 8, long memoryMiB = 16384, string machine = "builder 1") =>
        WorkerSettings.From(settings.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(one => one.Split('=', 2)).ToDictionary(one => one[0], one => one[1], StringComparer.Ordinal),
            "/home", machine, processors, memoryMiB);

    [Fact]
    public void WhatIsNotGivenFollowsFromTheMachine()
    {
        var settings = From(Needed);
        Assert.Equal(("grpcs://ferme.example.com:8980/", "/t", ""), (settings.Server.AbsoluteUri, settings.TokenFile, settings.Instance));
        // Three quarters of the memory, at 2 GiB each.
        Assert.Equal(("builder-1", 6), (settings.Offer.Name, settings.Offer.Slots));
        Assert.Equal([new("OSFamily", "linux"), new("ISA", "x86-64")], settings.Offer.Properties);
        Assert.Equal((new MicroVMSize(2048, 1), Path.Combine("/home", "FermeWorker"), 10L << 30, 1L << 30),
            (settings.Size, settings.Directory, settings.MaxCacheBytes, settings.MinFreeBytes));
        Assert.Equal(2, From(Needed, processors: 2).Offer.Slots);
        // One always, however little room there is.
        Assert.Equal(1, From(Needed, memoryMiB: 2048).Offer.Slots);
    }

    [Fact]
    public void EverythingCanBeGiven()
    {
        var settings = From("server=grpc+unix:///run/f.sock token-file=/t instance=main name=w.1 slots=3 microvm-memory=512 microvm-cpus=2 properties=gcc=16,pool=large,pool=a=b directory=/d max-size=5G min-free=0");
        Assert.Equal(("main", "w.1", 3, new MicroVMSize(512, 2), "/d", 5L << 30, 0L),
            (settings.Instance, settings.Offer.Name, settings.Offer.Slots, settings.Size, settings.Directory, settings.MaxCacheBytes, settings.MinFreeBytes));
        Assert.Equal([new("gcc", "16"), new("pool", "large"), new KeyValuePair<string, string>("pool", "a=b")], settings.Offer.Properties.Skip(2));
    }

    [Fact]
    public void ASizeWithoutASuffixIsInBytes()
    {
        var settings = From("server=grpc+unix:///s token-file=/t max-size=5000000 min-free=7k");
        Assert.Equal((5_000_000L, 7L << 10), (settings.MaxCacheBytes, settings.MinFreeBytes));
    }

    [Theory]
    [InlineData("token-file=/t", "needs the address of its Ferme")]
    [InlineData("server=grpc://f:1 token-file=/t", "there is no grpc://")]
    [InlineData("server=grpcs://f:1/path token-file=/t", "is not grpcs://")]
    [InlineData("server=grpcs://me@f:1 token-file=/t", "is not grpcs://")]
    [InlineData("server=f token-file=/t", "is not grpcs://")]
    [InlineData("server=http://f:1 token-file=/t", "is not grpcs://")]
    [InlineData("server=grpcs://f:1?x=1 token-file=/t", "is not grpcs://")]
    [InlineData("server=grpcs://f:1#x token-file=/t", "is not grpcs://")]
    [InlineData("server=grpc+unix://f/s token-file=/t", "is not grpcs://")]
    [InlineData("server=grpc+unix:/// token-file=/t", "is not grpcs://")]
    [InlineData("server=grpcs://f:1", "--scopes worker")]
    [InlineData(Needed + " name=a/b", "name: 'a/b' is not")]
    [InlineData(Needed + " name=", "name: '' is not")]
    [InlineData(Needed + " name=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "is not 1 to 64 letters")]
    [InlineData(Needed + " slots=0", "slots: '0' is not a whole number from 1 to 1024")]
    [InlineData(Needed + " slots=two", "slots: 'two'")]
    [InlineData(Needed + " slots=1025", "slots: '1025' is not a whole number from 1 to 1024")]
    [InlineData(Needed + " microvm-memory=128", "microvm-memory: '128' is not a whole number from 256")]
    [InlineData(Needed + " microvm-memory=32768", "more than this machine has: 16384 MiB and 8 processors")]
    [InlineData(Needed + " microvm-cpus=9", "more than this machine has")]
    [InlineData(Needed + " properties=gcc", "properties: 'gcc' is not name=value")]
    [InlineData(Needed + " properties==x", "properties: '=x' is not name=value")]
    [InlineData(Needed + " max-size=5X", "max-size: '5X' is not a size")]
    [InlineData(Needed + " max-size=", "max-size: '' is not a size")]
    [InlineData(Needed + " min-free=9999999999T", "min-free: '9999999999T' is not a size")]
    public void ASettingThatIsWrongIsNamed(string settings, string message) =>
        Assert.Contains(message, Assert.Throws<CommandLineException>(() => From(settings)).Message, StringComparison.Ordinal);

    [Fact]
    public void TheTokenIsReadFromAFileOfTheUsersOwn()
    {
        var file = Path.Combine(_root, "token");
        var settings = From($"server=grpcs://f:1 token-file={file}");
        Assert.Contains("cannot be read", Assert.Throws<CommandLineException>(settings.ReadToken).Message, StringComparison.Ordinal);
        File.WriteAllText(file, "  \n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Contains("holds no token", Assert.Throws<CommandLineException>(settings.ReadToken).Message, StringComparison.Ordinal);
        File.WriteAllText(file, "ferme-abc\n");
        Assert.Equal("ferme-abc", settings.ReadToken());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.OtherRead);
            Assert.Contains("chmod 600", Assert.Throws<CommandLineException>(settings.ReadToken).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ItsFileHasSettingsOfItsOwn()
    {
        using var home = new EnvironmentVariable("TAZEL_HOME", _root);
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "User")).FullName, "ferme_worker_options.txt");
        File.WriteAllText(file, "server: \"grpcs://f:1\";\ntoken-file: 'token';\nslots: 4;\n");
        var command = Assert.IsType<FermeCommand>(CommandLine.Parse(["ferme", "worker", "--slots", "2", "--directory", "d"]));
        Assert.Equal("worker", command.Action);
        var values = FermeOptionsFile.Worker.Effective(command, _root);
        Assert.Equal(("2", Path.Combine(_root, "User", "token"), Path.Combine(_root, "d")), (values["slots"], values["token-file"], values["directory"]));
        File.WriteAllText(file, "listen: x;");
        Assert.Contains("the settings are server, token-file",
            Assert.Throws<TazelOptionsException>(() => FermeOptionsFile.Worker.Read(file)).Diagnostic!.Help, StringComparison.Ordinal);
    }
}
