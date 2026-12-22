// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias guest;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Archive;
using Canonique.Tazel.MicroVM;
using Xunit;
using GuestMessageKind = guest::Canonique.Tazel.MicroVM.MessageKind;
using GuestProtocol = guest::Canonique.Tazel.MicroVM.MicroVMProtocol;
using GuestRunRequest = guest::Canonique.Tazel.MicroVM.RunRequest;

namespace Canonique.Tazel.Tests;

public sealed class MicroVMBranchCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tazel-mvm-cov-" + Guid.NewGuid().ToString("N"));

    public MicroVMBranchCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task MicroVMProtocolCoversBothHostAndGuestCopiesCompletely()
    {
        var ct = TestContext.Current.CancellationToken;

        // Host copy
        Assert.Equal("0.8.0 2", MicroVMProtocol.ReadyText("0.8.0"));
        Assert.Equal(2, MicroVMProtocol.ProtocolOf("0.8.0 2"));
        Assert.Equal(1, MicroVMProtocol.ProtocolOf("0.7.0"));
        Assert.Equal(1, MicroVMProtocol.ProtocolOf("0.7.0 nope"));

        using (var emptyPayload = new MemoryStream())
        {
            await MicroVMProtocol.WriteAsync(emptyPayload, MessageKind.Hello, ReadOnlyMemory<byte>.Empty, ct);
            emptyPayload.Position = 0;
            var msg = await MicroVMProtocol.ReadAsync(emptyPayload, ct);
            Assert.Equal(MessageKind.Hello, msg!.Value.Kind);
            Assert.Empty(msg.Value.Payload);
        }

        // Negative length header
        using (var neg = new MemoryStream([1, 255, 255, 255, 255]))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => MicroVMProtocol.ReadAsync(neg, ct));
        }

        // Truncated header (partial bytes then EOF -> EndOfStreamException)
        using (var partial = new MemoryStream([1, 2]))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => MicroVMProtocol.ReadAsync(partial, ct));
        }

        // Header with length > 0 and 0 payload bytes -> ReadExactlyAsync returns false at L136
        using (var noBody = new MemoryStream([1, 5, 0, 0, 0]))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => MicroVMProtocol.ReadAsync(noBody, ct));
        }

        // DecodeStatus null branch (L205)
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeStatus(null!));

        // DecodeRun error branches: negative/huge counts, truncated string (length <= payload.Length but > remaining), negative string length
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun([1, 2]));
        var negCount = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(negCount, -1);
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(negCount));
        var hugeCount = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(hugeCount, 100_000);
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(hugeCount));
        var negStrLen = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(negStrLen.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(negStrLen.AsSpan(4, 4), -1);
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(negStrLen));
        var truncStr = new byte[10];
        BinaryPrimitives.WriteInt32LittleEndian(truncStr.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(truncStr.AsSpan(4, 4), 8);
        Assert.Throws<InvalidDataException>(() => MicroVMProtocol.DecodeRun(truncStr));

        // Guest copy (Shared/MicroVMProtocol.cs compiled into tazel-guest)
        Assert.Equal("0.8.0 2", GuestProtocol.ReadyText("0.8.0"));
        Assert.Equal(2, GuestProtocol.ProtocolOf("0.8.0 2"));
        Assert.Equal(1, GuestProtocol.ProtocolOf("0.7.0"));
        Assert.Equal(1, GuestProtocol.ProtocolOf("0.7.0 nope"));
        Assert.Equal("/a/b", GuestProtocol.DecodePath(GuestProtocol.EncodePath("/a/b")));
        Assert.Equal(42, GuestProtocol.DecodeStatus(GuestProtocol.EncodeStatus(42)));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeStatus([1]));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeStatus(null!));

        var gReq = new GuestRunRequest(["echo", "hi"], new Dictionary<string, string> { ["K"] = "V" }, "/work");
        var gBytes = GuestProtocol.Encode(gReq);
        using (var ms = new MemoryStream())
        {
            await GuestProtocol.WriteAsync(ms, GuestMessageKind.Run, gBytes, ct);
            await GuestProtocol.WriteAsync(ms, GuestMessageKind.Hello, ReadOnlyMemory<byte>.Empty, ct);
            ms.Position = 0;
            var r1 = await GuestProtocol.ReadAsync(ms, ct);
            var decoded = GuestProtocol.DecodeRun(r1!.Value.Payload);
            Assert.Equal(["echo", "hi"], decoded.Arguments);
            Assert.Equal("V", decoded.Environment["K"]);
            Assert.Equal("/work", decoded.Directory);
            var r2 = await GuestProtocol.ReadAsync(ms, ct);
            Assert.Equal(GuestMessageKind.Hello, r2!.Value.Kind);
            Assert.Null(await GuestProtocol.ReadAsync(ms, ct));
        }

        using (var badLen = new MemoryStream([1, 255, 255, 255, 127]))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => GuestProtocol.ReadAsync(badLen, ct));
        }

        using (var badNeg = new MemoryStream([1, 255, 255, 255, 255]))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => GuestProtocol.ReadAsync(badNeg, ct));
        }

        using (var truncBody = new MemoryStream([1, 10, 0, 0, 0, 1, 2]))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => GuestProtocol.ReadAsync(truncBody, ct));
        }

        using (var gNoBody = new MemoryStream([1, 5, 0, 0, 0]))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => GuestProtocol.ReadAsync(gNoBody, ct));
        }

        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun([.. gBytes, 0]));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun([1, 2]));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun(negCount));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun(hugeCount));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun(negStrLen));
        Assert.Throws<InvalidDataException>(() => GuestProtocol.DecodeRun(truncStr));
    }

    [Fact]
    public async Task BackendsAndStreamsCoverValidationCapabilitiesAndTransport()
    {
        var ct = TestContext.Current.CancellationToken;

        // UnsupportedBackend
        var unsup = new UnsupportedBackend("fake", "not here");
        Assert.Equal("fake", unsup.Name);
        Assert.Equal("not here", unsup.Unavailable());
        Assert.Equal("none", unsup.GetCapabilities().Guest);
        await Assert.ThrowsAsync<MicroVMException>(() => unsup.GuestIdentityAsync(ct));
        await Assert.ThrowsAsync<MicroVMException>(() => unsup.CreateAsync(new MicroVmSettings([], new MicroVMSize(256, 1), false), ct));

        // MicroVmBackends.Use + Select (unavailable & available)
        using (MicroVmBackends.Use(unsup))
        {
            var err = Assert.Throws<MicroVMException>(MicroVmBackends.Select);
            Assert.Contains("fake: not here", err.Message, StringComparison.Ordinal);
        }

        var okBackend = new FakeBackend(new MicroVmCapabilities(false, 1024, 4, true, "linux-x86_64"));
        using (MicroVmBackends.Use(okBackend))
        {
            Assert.Same(okBackend, MicroVmBackends.Select());
        }

        // MicroVmBackends.Check all validation branches
        MicroVmBackends.Check(okBackend, new MicroVmSettings([new SharedDirectory(_root, false)], new MicroVMSize(512, 2), false), "test");
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(512, 2), true), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(128, 2), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(2048, 2), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(512, 0), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([], new MicroVMSize(512, 8), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([new SharedDirectory("relative", false)], new MicroVMSize(512, 1), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([new SharedDirectory("/", false)], new MicroVMSize(512, 1), false), "test"));
        Assert.Throws<MicroVMException>(() => MicroVmBackends.Check(okBackend, new MicroVmSettings([new SharedDirectory(Path.Combine(_root, "nope"), false)], new MicroVMSize(512, 1), false), "test"));

        // Network allowed capability branch
        var netBackend = new FakeBackend(new MicroVmCapabilities(true, 1024, 4, true, "linux-x86_64"));
        MicroVmBackends.Check(netBackend, new MicroVmSettings([], new MicroVMSize(512, 1), true), "test");

        // CloudHypervisorBackend probe & ForHost
        var ch = new CloudHypervisorBackend();
        Assert.Equal("cloud-hypervisor", ch.Name);
        Assert.True(ch.GetCapabilities().MaxMemoryMiB >= 256);
        _ = ch.Unavailable();
        Assert.NotEmpty(MicroVmBackends.ForHost());

        // ChunkReadStream
        using (var chunks = new ChunkReadStream())
        {
            Assert.True(chunks.CanRead);
            Assert.False(chunks.CanSeek);
            Assert.False(chunks.CanWrite);
            Assert.Throws<NotSupportedException>(() => chunks.Length);
            Assert.Throws<NotSupportedException>(() => chunks.Position);
            Assert.Throws<NotSupportedException>(() => chunks.Position = 0);
            Assert.Throws<NotSupportedException>(() => chunks.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => chunks.SetLength(0));
            Assert.Throws<NotSupportedException>(() => chunks.Write([1], 0, 1));
            chunks.Flush();

            chunks.Add("hello"u8.ToArray());
            chunks.Complete();
            var buf = new byte[2];
            Assert.Equal(2, chunks.Read(buf, 0, 2));
            Assert.Equal("he", Encoding.ASCII.GetString(buf));
            var buf2 = new byte[10];
            Assert.Equal(3, await chunks.ReadAsync(buf2, 0, 10, ct));
            Assert.Equal("llo", Encoding.ASCII.GetString(buf2, 0, 3));
            Assert.Equal(0, await chunks.ReadAsync(buf2.AsMemory(), ct));
        }

        // MessageWriteStream
        var sent = new List<byte[]>();
        using (var writer = new MessageWriteStream((data, _) => { sent.Add(data.ToArray()); return Task.CompletedTask; }))
        {
            Assert.False(writer.CanRead);
            Assert.False(writer.CanSeek);
            Assert.True(writer.CanWrite);
            Assert.Throws<NotSupportedException>(() => writer.Length);
            Assert.Throws<NotSupportedException>(() => writer.Position);
            Assert.Throws<NotSupportedException>(() => writer.Position = 0);
            Assert.Throws<NotSupportedException>(() => writer.Read(new byte[1], 0, 1));
            Assert.Throws<NotSupportedException>(() => writer.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => writer.SetLength(0));
            writer.Flush();
            await writer.FlushAsync(ct);

            await writer.WriteAsync(ReadOnlyMemory<byte>.Empty, ct);
            Assert.Empty(sent);
            writer.Write("ab"u8.ToArray(), 0, 2);
            await writer.WriteAsync("cd"u8.ToArray(), 0, 2, ct);
            Assert.Equal(2, sent.Count);
        }

        // GuestPluginHostTransport normal & MicroVMException -> -1
        var okInstance = new FakeInstance(new FakeGuestSession(Task.FromResult(0)));
        await using (var transport = await GuestPluginHostTransport.StartAsync(okInstance, _root, ct))
        {
            Assert.NotNull(transport.Input);
            Assert.NotNull(transport.Output);
            Assert.Equal("diag", transport.Diagnostics);
            Assert.Equal(0, await transport.Exited);
            transport.Kill();
        }

        var failingInstance = new FakeInstance(new FakeGuestSession(Task.FromException<int>(new MicroVMException("died"))));
        await using (var failTransport = await GuestPluginHostTransport.StartAsync(failingInstance, _root, ct))
        {
            Assert.Equal(-1, await failTransport.Exited);
        }
    }

    [Fact]
    public void MicroVMFilesCheckImageAndIdentityCoverAllBranches()
    {
        var imageDir = Path.Combine(_root, "img");
        Directory.CreateDirectory(imageDir);
        File.WriteAllText(Path.Combine(imageDir, "vmlinux"), "kernel");
        var vmlinuxHash = Sha256Sums.Sha256(Path.Combine(imageDir, "vmlinux"));

        // Missing entry in SHA256SUMS
        File.WriteAllText(Path.Combine(imageDir, "SHA256SUMS"), $"{vmlinuxHash}  vmlinux\n");
        Assert.Contains("does not name initramfs.cpio.gz",
            Assert.Throws<MicroVMException>(() => MicroVMFiles.CheckImage(imageDir)).Message, StringComparison.Ordinal);

        // Missing file on disk
        File.WriteAllText(Path.Combine(imageDir, "SHA256SUMS"), $"{vmlinuxHash}  vmlinux\n{vmlinuxHash}  initramfs.cpio.gz\n");
        Assert.Contains("does not match",
            Assert.Throws<MicroVMException>(() => MicroVMFiles.CheckImage(imageDir)).Message, StringComparison.Ordinal);

        // Valid image
        File.WriteAllText(Path.Combine(imageDir, "initramfs.cpio.gz"), "kernel");
        MicroVMFiles.CheckImage(imageDir);
        var id = MicroVMFiles.IdentityOf(imageDir);
        Assert.Equal(64, id.Length);
    }

    [Fact]
    public async Task MicroVMFilesFindAsyncAndCloudHypervisorBackendOnLinux()
    {
        if (!OperatingSystem.IsLinux()
            || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64
            || !File.Exists("/dev/kvm"))
        {
            return;
        }

        await RunMicroVMFilesFindAsyncLinuxAsync();
    }

    [SupportedOSPlatform("linux")]
    private async Task RunMicroVMFilesFindAsyncLinuxAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var origXdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        var origImg = Environment.GetEnvironmentVariable("TAZEL_MICROVM_IMAGE");
        var origMon = Environment.GetEnvironmentVariable("TAZEL_CLOUD_HYPERVISOR");
        var origFs = Environment.GetEnvironmentVariable("TAZEL_VIRTIOFSD");

        try
        {
            var imgDir = Path.Combine(_root, "valid-img");
            Directory.CreateDirectory(imgDir);
            var kernel = Path.Combine(imgDir, "vmlinux");
            var initrd = Path.Combine(imgDir, "initramfs.cpio.gz");
            File.WriteAllText(kernel, "k");
            File.WriteAllText(initrd, "i");
            File.WriteAllText(
                Path.Combine(imgDir, "SHA256SUMS"),
                $"{Sha256Sums.Sha256(kernel)}  vmlinux\n{Sha256Sums.Sha256(initrd)}  initramfs.cpio.gz\n");

            var dummyMon = WriteScript("dummy-ch.sh", "#!/bin/sh\nexit 0\n");
            var dummyFs = WriteScript("dummy-fsd.sh", "#!/bin/sh\nexit 0\n");
            var xdgRoot = Path.Combine(_root, "xdg-cache");

            // 1. All env overrides set.
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", xdgRoot);
            Environment.SetEnvironmentVariable("TAZEL_MICROVM_IMAGE", imgDir);
            Environment.SetEnvironmentVariable("TAZEL_CLOUD_HYPERVISOR", dummyMon);
            Environment.SetEnvironmentVariable("TAZEL_VIRTIOFSD", dummyFs);

            var found1 = await MicroVMFiles.FindAsync(new Version(0, 8, 0), _ => { }, ct);
            Assert.Equal(kernel, found1.Kernel);
            Assert.Equal(initrd, found1.Initramfs);
            Assert.Equal(dummyMon, found1.Monitor);
            Assert.Equal(dummyFs, found1.Virtiofsd);
            Assert.NotEmpty(found1.Identity);

            // CloudHypervisorBackend.GuestIdentityAsync called twice -> exercises both null and cached _files branches.
            var chBackend = new CloudHypervisorBackend { Status = _ => { } };
            var id1 = await chBackend.GuestIdentityAsync(ct);
            var id2 = await chBackend.GuestIdentityAsync(ct);
            Assert.Equal(found1.Identity, id1);
            Assert.Equal(id1, id2);

            // 2. XDG_CACHE_HOME unset -> falls back to ~/.cache/tazel.
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", null);
            var found2 = await MicroVMFiles.FindAsync(new Version(0, 8, 0), _ => { }, ct);
            Assert.Equal(found1.Identity, found2.Identity);

            // 3. TAZEL_MICROVM_IMAGE unset with pre-cached image in XDG_CACHE_HOME + TAZEL_VIRTIOFSD unset (host discovery).
            var cachedImg = Path.Combine(xdgRoot, "tazel", "microvm", "0.8.0");
            Directory.CreateDirectory(cachedImg);
            File.Copy(kernel, Path.Combine(cachedImg, "vmlinux"), overwrite: true);
            File.Copy(initrd, Path.Combine(cachedImg, "initramfs.cpio.gz"), overwrite: true);
            File.Copy(Path.Combine(imgDir, "SHA256SUMS"), Path.Combine(cachedImg, "SHA256SUMS"), overwrite: true);

            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", xdgRoot);
            Environment.SetEnvironmentVariable("TAZEL_MICROVM_IMAGE", null);
            var hasHostVirtiofsd = File.Exists("/usr/libexec/virtiofsd")
                || File.Exists("/usr/lib/virtiofsd")
                || File.Exists("/usr/lib/qemu/virtiofsd");
            if (hasHostVirtiofsd)
            {
                Environment.SetEnvironmentVariable("TAZEL_VIRTIOFSD", null);
            }

            var found3 = await MicroVMFiles.FindAsync(new Version(0, 8, 0), _ => { }, ct);
            Assert.Equal(Path.Combine(cachedImg, "vmlinux"), found3.Kernel);
            Assert.Equal(found1.Identity, found3.Identity);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", origXdg);
            Environment.SetEnvironmentVariable("TAZEL_MICROVM_IMAGE", origImg);
            Environment.SetEnvironmentVariable("TAZEL_CLOUD_HYPERVISOR", origMon);
            Environment.SetEnvironmentVariable("TAZEL_VIRTIOFSD", origFs);
        }
    }

    private string WriteScript(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private sealed class FakeBackend(MicroVmCapabilities capabilities) : IMicroVmBackend
    {
        public string Name => "fake";
        public string? Unavailable() => null;
        public MicroVmCapabilities GetCapabilities() => capabilities;
        public Task<string> GuestIdentityAsync(CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult("id");
        }

        public Task<MicroVmInstance> CreateAsync(MicroVmSettings settings, CancellationToken cancel)
        {
            ArgumentNullException.ThrowIfNull(settings);
            cancel.ThrowIfCancellationRequested();
            throw new NotSupportedException();
        }
    }

    private sealed class FakeInstance(IGuestSession session) : MicroVmInstance
    {
        public override string GuestIdentity => "id";
        public override Task<int> RunAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, Stream output, Stream errors,
            CancellationToken cancel)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            ArgumentNullException.ThrowIfNull(environment);
            ArgumentNullException.ThrowIfNull(directory);
            ArgumentNullException.ThrowIfNull(output);
            ArgumentNullException.ThrowIfNull(errors);
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }

        public override Task<IGuestSession> OpenAsync(
            IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string directory, CancellationToken cancel)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            ArgumentNullException.ThrowIfNull(environment);
            ArgumentNullException.ThrowIfNull(directory);
            cancel.ThrowIfCancellationRequested();
            return Task.FromResult(session);
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeGuestSession(Task<int> exited) : IGuestSession
    {
        public Stream Input { get; } = new MemoryStream();
        public Stream Output { get; } = new MemoryStream();
        public Task<int> Exited { get; } = exited;
        public string Diagnostics => "diag";
        public void Kill()
        {
            // No-op test double.
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
