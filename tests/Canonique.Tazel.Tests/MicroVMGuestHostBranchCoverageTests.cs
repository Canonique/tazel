// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

extern alias guest;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using Xunit;
using GuestAgent = guest::Canonique.Tazel.Guest.Agent;
using GuestHost = guest::Canonique.Tazel.Guest.IGuestHost;
using GuestLibc = guest::Canonique.Tazel.Guest.Libc;
using GuestMessageKind = guest::Canonique.Tazel.MicroVM.MessageKind;
using GuestProgram = guest::Canonique.Tazel.Guest.Program;
using GuestProtocol = guest::Canonique.Tazel.MicroVM.MicroVMProtocol;
using GuestShare = guest::Canonique.Tazel.Guest.Share;

namespace Canonique.Tazel.Tests;

public sealed class MicroVMGuestHostBranchCoverageTests
{
    [Fact]
    public void GuestBootServeAndProgramRunCoverAllHostBranchesOnLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        RunGuestHostTestsLinux();
    }

    [SupportedOSPlatform("linux")]
    private static void RunGuestHostTestsLinux()
    {
        // 1. Agent.Boot: merged /usr with /usr/sbin and /usr/lib64, ro + rw shares, existing & missing link paths
        var host1 = new FakeGuestHost
        {
            Dirs = { "/usr/bin", "/usr/sbin", "/usr/lib64" },
            ExistingPaths = { "/bin" },
        };
        var agent1 = new GuestAgent([new GuestShare("s0", "/work", false), new GuestShare("s1", "/ro", true)], host1);
        agent1.Boot();
        Assert.Contains(host1.Links, l => l == ("/sbin", "usr/sbin"));
        Assert.Contains(host1.Links, l => l == ("/lib64", "usr/lib64"));
        Assert.DoesNotContain(host1.Links, l => l.Path == "/bin");

        // 2. Agent.Boot: merged /usr WITHOUT /usr/sbin and /usr/lib64 (fallback to usr/bin and usr/lib)
        var host2 = new FakeGuestHost { Dirs = { "/usr/bin" } };
        new GuestAgent([], host2).Boot();
        Assert.Contains(host2.Links, l => l == ("/sbin", "usr/bin"));
        Assert.Contains(host2.Links, l => l == ("/lib64", "usr/lib"));

        // 3. Agent.Boot: no /usr/bin at all
        var host3 = new FakeGuestHost();
        new GuestAgent([], host3).Boot();
        Assert.Empty(host3.Links);

        // 4. Agent.Boot: MountOrFail throws IOException when Mount != 0
        var hostFailMount = new FakeGuestHost { FailMountTarget = "/sys" };
        Assert.Throws<IOException>(() => new GuestAgent([], hostFailMount).Boot());

        // 5. Agent.Serve: Socket < 0, Bind != 0, Listen != 0
        Assert.Throws<IOException>(() => new GuestAgent([], new FakeGuestHost { SocketResult = -1 }).Serve());
        Assert.Throws<IOException>(() => new GuestAgent([], new FakeGuestHost { BindResult = -1 }).Serve());
        Assert.Throws<IOException>(() => new GuestAgent([], new FakeGuestHost { ListenResult = -1 }).Serve());

        // 6. Agent.Serve: Accept returns -1 once, then connection 1 carrying PowerOff
        var hostServe = new FakeGuestHost();
        hostServe.AcceptQueue.Enqueue(-1);
        hostServe.AcceptQueue.Enqueue(1);
        hostServe.Streams[1] = PowerOffStream();
        new GuestAgent([], hostServe).Serve();

        // 7. Program.Run: /proc mount fails -> catches IOException and powers off
        var progFailProc = new FakeGuestHost { FailMountTarget = "/proc" };
        Assert.Equal(0, GuestProgram.Run(progFailProc));
        Assert.True(progFailProc.PoweredOff);

        // 8. Program.Run: invalid cmdline -> catches FormatException and powers off
        var progBadCmd = new FakeGuestHost { Cmdline = "tazel.share=broken" };
        Assert.Equal(0, GuestProgram.Run(progBadCmd));
        Assert.True(progBadCmd.PoweredOff);

        // 9. Program.Run: full happy path -> mounts /proc, parses share, boots, serves PowerOff, powers off
        var encodedWork = GuestProtocol.EncodePath("/work");
        var progOk = new FakeGuestHost { Cmdline = $"quiet tazel.share=s0,rw,{encodedWork}" };
        progOk.AcceptQueue.Enqueue(1);
        progOk.Streams[1] = PowerOffStream();
        Assert.Equal(0, GuestProgram.Run(progOk));
        Assert.True(progOk.PoweredOff);
        Assert.True(progOk.Resolved);
    }

    private static MemoryStream PowerOffStream()
    {
        var ms = new MemoryStream();
        GuestProtocol.WriteAsync(ms, GuestMessageKind.PowerOff, ReadOnlyMemory<byte>.Empty, CancellationToken.None).GetAwaiter().GetResult();
        ms.Position = 0;
        return ms;
    }

    [SupportedOSPlatform("linux")]
    private sealed class FakeGuestHost : GuestHost
    {
        public bool Resolved { get; private set; }
        public bool PoweredOff { get; private set; }
        public string Cmdline { get; init; } = "";
        public string? FailMountTarget { get; init; }
        public int SocketResult { get; init; } = 10;
        public int BindResult { get; init; }
        public int ListenResult { get; init; }
        public HashSet<string> Dirs { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ExistingPaths { get; } = new(StringComparer.Ordinal);
        public List<(string Path, string Target)> Links { get; } = [];
        public ConcurrentQueue<int> AcceptQueue { get; } = new();
        public Dictionary<int, Stream> Streams { get; } = [];

        public void Resolve() => Resolved = true;

        public int Mount(string source, string target, string type, ulong flags, string? data)
        {
            _ = (source, type, flags, data);
            return target == FailMountTarget ? -1 : 0;
        }

        public void CreateDirectory(string path) => _ = path;

        public bool DirectoryExists(string path) => Dirs.Contains(path);

        public bool PathExists(string path) => ExistingPaths.Contains(path);

        public void CreateSymbolicLink(string path, string target) => Links.Add((path, target));

        public void SetHostName(ReadOnlySpan<byte> name) => _ = name.Length;

        public void SetPath(string value) => _ = value;

        public string ReadCmdline() => Cmdline;

        public int Socket() => SocketResult;

        public int Bind(int fd, GuestLibc.SockaddrVM address)
        {
            _ = (fd, address);
            return BindResult;
        }

        public int Listen(int fd, int backlog)
        {
            _ = (fd, backlog);
            return ListenResult;
        }

        public int Accept(int listener)
        {
            _ = listener;
            if (AcceptQueue.TryDequeue(out var conn))
            {
                return conn;
            }

            Thread.Sleep(5);
            return -1;
        }

        public Stream OpenStream(int connection) => Streams[connection];

        public string LastError() => "mock errno";

        public void PowerOff() => PoweredOff = true;
    }
}
