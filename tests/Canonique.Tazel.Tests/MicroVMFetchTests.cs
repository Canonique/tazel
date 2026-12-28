// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.MicroVM;
using Canonique.Tazel.Packaging;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>What is fetched for a MicroVM, from releases that a handler stands in for.</summary>
public sealed class MicroVMFetchTests : IDisposable
{
    private const string Archive = "tazel-microvm-9.8.7-x86_64.tazel.tar.xz";
    private const string Release = "https://github.com/Canonique/tazel/releases/download/tazel-9.8.7/";

    private static readonly Version Tazel = new(9, 8, 7);

    private readonly string _root = Directory.CreateTempSubdirectory("tazel-microvm-").FullName;
    private readonly Releases _releases = new();
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal);

    public MicroVMFetchTests()
    {
        _environment["XDG_CACHE_HOME"] = Path.Combine(_root, "cache");
        _environment["TAZEL_CLOUD_HYPERVISOR"] = "/opt/cloud-hypervisor";
        _environment["TAZEL_VIRTIOFSD"] = "/opt/virtiofsd";
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Cached => Path.Combine(_root, "cache", "tazel", "microvm", "9.8.7");

    public void Dispose()
    {
        _releases.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static void SkipWithoutKvm() => Assert.SkipUnless(
        OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64 && File.Exists("/dev/kvm"),
        "a MicroVM is found only on x86_64 Linux with KVM");

    private Task<MicroVMFiles> FindAsync(List<string>? said = null) => MicroVMFiles.FindAsync(
        Tazel, said is null ? _ => { } : said.Add, name => _environment.GetValueOrDefault(name), _releases, Cancel);

    // The release's image archive and its .sha256sums, as they are published.
    private void Publish(string kernel, bool rightSum = true)
    {
        var source = Path.Combine(_root, "image");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "vmlinux"), kernel);
        File.WriteAllText(Path.Combine(source, "initramfs.cpio.gz"), "initramfs");
        File.WriteAllLines(Path.Combine(source, "SHA256SUMS"),
            new[] { "vmlinux", "initramfs.cpio.gz" }.Select(name => Sha256Sums.Line(Path.Combine(source, name)).TrimEnd()));
        var archive = Path.Combine(_root, Archive);
        TazelPackageArchive.Write(source, "tazel-microvm-9.8.7", archive, ["SHA256SUMS", "initramfs.cpio.gz", "vmlinux"]);
        _releases.Files[Release + Archive] = File.ReadAllBytes(archive);
        _releases.Files[Release + Archive + ".sha256sums"] = System.Text.Encoding.UTF8.GetBytes(
            rightSum ? Sha256Sums.Line(archive) : $"{new string('0', 64)}  {Archive}\n");
    }

    [Fact]
    public async Task TheImageOfThisReleaseIsFetchedCheckedAndKept()
    {
        SkipWithoutKvm();
        Publish("kernel");
        var said = new List<string>();

        var found = await FindAsync(said);

        Assert.Equal(Path.Combine(Cached, "vmlinux"), found.Kernel);
        Assert.Equal("kernel", await File.ReadAllTextAsync(found.Kernel, Cancel));
        Assert.Equal("/opt/cloud-hypervisor", found.Monitor);
        Assert.Equal("/opt/virtiofsd", found.Virtiofsd);
        Assert.Equal(MicroVMFiles.IdentityOf(Cached), found.Identity);
        Assert.Equal([$"fetching the MicroVM image {Archive}"], said);
        Assert.Equal([Release + Archive + ".sha256sums", Release + Archive], _releases.Asked);
        Assert.Equal([Cached], Directory.GetFileSystemEntries(Path.GetDirectoryName(Cached)!));

        // Once it is there the network is not asked again.
        Project.Network.IsForbidden = true;
        Assert.Equal(found.Identity, (await FindAsync(said)).Identity);
        Assert.Equal(2, _releases.Asked.Count);
        Assert.Single(said);
    }

    [Fact]
    public async Task AnArchiveThatDoesNotMatchItsSumIsNotUnpacked()
    {
        SkipWithoutKvm();
        Publish("kernel", rightSum: false);

        var error = await Assert.ThrowsAsync<MicroVMException>(() => FindAsync());

        Assert.Equal($"{Release}{Archive} does not match its .sha256sums", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(Path.GetDirectoryName(Cached)!));
    }

    [Fact]
    public async Task HalfAnImageIsReplaced()
    {
        SkipWithoutKvm();
        Publish("kernel");
        Directory.CreateDirectory(Cached);
        await File.WriteAllTextAsync(Path.Combine(Cached, "vmlinux"), "half", Cancel);
        Assert.Equal("kernel", await File.ReadAllTextAsync((await FindAsync()).Kernel, Cancel));
        Assert.Equal([Cached], Directory.GetFileSystemEntries(Path.GetDirectoryName(Cached)!));
    }

    [Fact]
    public async Task SeveralMayFetchTheImageAtOnce()
    {
        SkipWithoutKvm();
        Publish("kernel");
        var found = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => FindAsync(), Cancel)));
        Assert.All(found, one => Assert.Equal("kernel", File.ReadAllText(one.Kernel)));
        Assert.Equal([Cached], Directory.GetFileSystemEntries(Path.GetDirectoryName(Cached)!));
    }

    [Fact]
    public async Task AReleaseWithoutAnImageSaysHowToBuildOne()
    {
        SkipWithoutKvm();

        var error = await Assert.ThrowsAsync<MicroVMException>(() => FindAsync());

        Assert.Equal(
            $"{Release}{Archive}.sha256sums answered 404; build the image with dotnet run microvm/build.cs and set TAZEL_MICROVM_IMAGE",
            error.Message);
    }

    [Fact]
    public async Task AMonitorThatIsNotTheReleaseIsNotKeptOrRun()
    {
        SkipWithoutKvm();
        Publish("kernel");
        _environment.Remove("TAZEL_CLOUD_HYPERVISOR");
        const string url = $"https://github.com/cloud-hypervisor/cloud-hypervisor/releases/download/{MicroVMFiles.MonitorVersion}/cloud-hypervisor-static";
        _releases.Files[url] = "not the monitor"u8.ToArray();
        var said = new List<string>();

        var error = await Assert.ThrowsAsync<MicroVMException>(() => FindAsync(said));

        Assert.StartsWith($"{url} has the SHA-256 ", error.Message, StringComparison.Ordinal);
        Assert.EndsWith($", not that of Cloud Hypervisor {MicroVMFiles.MonitorVersion}", error.Message, StringComparison.Ordinal);
        Assert.Contains($"fetching Cloud Hypervisor {MicroVMFiles.MonitorVersion}", said);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "cache", "tazel", "cloud-hypervisor"), "*", SearchOption.AllDirectories));
    }

    private sealed class Releases : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Asked)
            {
                Asked.Add(url);
            }

            return Task.FromResult(Files.TryGetValue(url, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
