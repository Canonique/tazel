// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Daemon;
using Canonique.Tazel.Output;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>Commands that run in the daemon, over a real socket but in this process.</summary>
[Collection("environment")]
public sealed class DaemonRunTests : IAsyncLifetime
{
    private static readonly string[] Build = ["build", "//..."];

    private readonly string _directory = Directory.CreateTempSubdirectory("tzd").FullName;
    private readonly string _workingDirectory = Directory.GetCurrentDirectory();
    private readonly System.Collections.IDictionary _environment = Environment.GetEnvironmentVariables();
    private readonly CancellationTokenSource _stop = new();
    private readonly MemoryStream _output = new();
    private readonly MemoryStream _errors = new();
    private readonly MemoryStream _secondOutput = new();
    private readonly MemoryStream _secondErrors = new();
    private readonly BlockedStream _blocked = new();
    private DaemonServer? _server;
    private Task<int>? _running;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private DaemonConfig Config => new(_directory, Path.Combine(_directory, "d.sock"), Path.Combine(_directory, "d.json"),
        Environment.ProcessPath!, "this-build", DaemonMode.Auto, 0, DaemonConfig.DefaultMaxHeapBytes);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_running is not null)
        {
            await _running;
        }

        _server?.Dispose();
        Directory.SetCurrentDirectory(_workingDirectory);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (!_environment.Contains(entry.Key))
            {
                Environment.SetEnvironmentVariable((string)entry.Key, null);
            }
        }

        foreach (System.Collections.DictionaryEntry entry in _environment)
        {
            Environment.SetEnvironmentVariable((string)entry.Key, (string?)entry.Value);
        }

        _stop.Dispose();
        await _output.DisposeAsync();
        await _errors.DisposeAsync();
        await _secondOutput.DisposeAsync();
        await _secondErrors.DisposeAsync();
        await _blocked.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task OutputAndStatusComeBack()
    {
        await StartAsync(async (arguments, directory, output, _, _) =>
        {
            await output.WriteAsync($"{string.Join(' ', arguments)} in {directory} ş\n");
            // More than one frame holds.
            await output.WriteAsync(new string('x', DaemonFrames.MaxPayloadBytes + 10));
            return 7;
        });

        Assert.Equal(7, await RunAsync());
        var text = Encoding.UTF8.GetString(_output.ToArray());
        Assert.StartsWith($"build //... in {_directory} ş\n", text, StringComparison.Ordinal);
        Assert.EndsWith(new string('x', DaemonFrames.MaxPayloadBytes + 10), text, StringComparison.Ordinal);
        Assert.Equal(0, _errors.Length);
    }

    [Fact]
    public async Task TheCommandSeesTheClientsEnvironmentAndDirectory()
    {
        string? seen = null, leftover = "?", current = null;
        // As the system names it to a process that is there: macOS keeps its temporary directory behind a symbolic link.
        Directory.SetCurrentDirectory(_directory);
        var real = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(_workingDirectory);
        await StartAsync((_, _, _, _, _) =>
        {
            seen = Environment.GetEnvironmentVariable("TAZEL_TEST_CLIENT");
            leftover = Environment.GetEnvironmentVariable("TAZEL_TEST_LEFTOVER");
            current = Directory.GetCurrentDirectory();
            // What a command changes must not reach the next one.
            Environment.SetEnvironmentVariable("TAZEL_TEST_LEFTOVER", "from the command before");
            return Task.FromResult(0);
        });

        await SendAsync("first");
        Assert.Equal("first", seen);
        Assert.Null(leftover);
        Assert.Equal(real, current);
        await SendAsync("second");
        Assert.Equal("second", seen);
        Assert.Null(leftover);
    }

    [Fact]
    public async Task CancellingTheClientCancelsTheCommand()
    {
        var begun = new TaskCompletionSource();
        await StartAsync(async (_, _, _, _, cancel) =>
        {
            begun.SetResult();
            await Task.Delay(Timeout.Infinite, cancel);
            return 0;
        });

        using var source = new CancellationTokenSource();
        var run = RunAsync(source.Token);
        await begun.Task.WaitAsync(Cancel);
        await source.CancelAsync();
        Assert.Equal(130, await run);
    }

    [Theory]
    [InlineData("")]
    [InlineData("it never read this")] // The system then reports a reset instead of an end.
    public async Task AClientThatGoesAwayEndsItsCommand(string unread)
    {
        var ended = new TaskCompletionSource();
        var begun = new TaskCompletionSource();
        await StartAsync(async (_, _, output, _, cancel) =>
        {
            await output.WriteAsync(unread);
            begun.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancel);
            }
            finally
            {
                ended.SetResult();
            }

            return 0;
        });

        using (var socket = await ConnectAsync())
        {
            await using var stream = new NetworkStream(socket);
            await stream.WriteAsync(Request("x").ToBytes(), Cancel);
            await begun.Task.WaitAsync(Cancel);
        }

        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
    }

    [Fact]
    public async Task ASecondCommandWaitsAndStatusDoesNot()
    {
        var release = new TaskCompletionSource();
        var begun = new TaskCompletionSource();
        var at = 0;
        var most = 0;
        await StartAsync(async (_, _, _, _, _) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref at));
            begun.TrySetResult();
            await release.Task;
            Interlocked.Decrement(ref at);
            return 0;
        });

        var first = RunAsync();
        await begun.Task.WaitAsync(Cancel);
        var second = DaemonRunner.TryRunAsync(Build, _directory, Config, _secondOutput, _secondErrors, Cancel);
        var status = await DaemonClient.TryStatusAsync(Config, Cancel);
        Assert.Equal("tazel build //...", status?.ActiveCommand);
        while (_secondErrors.Length == 0)
        {
            await Task.Delay(10, Cancel);
        }

        release.SetResult();
        Assert.Equal(0, await first);
        Assert.Equal(0, await second);
        Assert.Equal(1, most);
        Assert.Contains("waiting for another command", Encoding.UTF8.GetString(_secondErrors.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhoWouldNotWaitWithoutADaemonDoesNotWaitForIt()
    {
        var release = new TaskCompletionSource();
        var begun = new TaskCompletionSource();
        await StartAsync(async (_, _, _, _, _) =>
        {
            begun.TrySetResult();
            await release.Task;
            return 0;
        });
        var other = Directory.CreateDirectory(Path.Combine(_directory, "other")).FullName;

        var first = RunAsync();
        await begun.Task.WaitAsync(Cancel);
        // Another module, and a query, which writes nothing. Nobody wishes for a second daemon while this one is at work.
        var wishes = 0;
        DaemonWish Wish()
        {
            wishes++;
            return DaemonWish.Aloud;
        }

        Assert.Null(await DaemonRunner.TryRunAsync(Build, other, Config, _secondOutput, _secondErrors, Cancel, Wish));
        Assert.Null(await DaemonRunner.TryRunAsync(["query", "//..."], _directory, Config, _secondOutput, _secondErrors, Cancel, Wish));
        Assert.Equal((2, 0L), (wishes, _secondErrors.Length));

        release.SetResult();
        Assert.Equal(0, await first);
        // It is free now, and nobody is asked about a daemon that runs.
        Assert.Equal(0, await DaemonRunner.TryRunAsync(Build, other, Config, _secondOutput, _secondErrors, Cancel, Wish));
        Assert.Equal(2, wishes);
    }

    [Fact]
    public async Task ShutdownLetsTheCommandFinish()
    {
        var release = new TaskCompletionSource();
        var begun = new TaskCompletionSource();
        await StartAsync(async (_, _, output, _, _) =>
        {
            begun.SetResult();
            await release.Task;
            await output.WriteAsync("finished");
            return 3;
        });

        var run = RunAsync();
        await begun.Task.WaitAsync(Cancel);
        await DaemonProtocol.SendAsync(Config.SocketPath, new DaemonRequest(DaemonProtocol.ProtocolVersion, "shutdown"),
            TimeSpan.FromSeconds(5), Cancel);
        release.SetResult();
        Assert.Equal(3, await run);
        Assert.Equal("finished", Encoding.UTF8.GetString(_output.ToArray()));
        Assert.Equal(0, await _running!.WaitAsync(TimeSpan.FromSeconds(10), Cancel));
    }

    [Fact]
    public async Task ShutdownGivesWaitingCommandsBack()
    {
        var release = new TaskCompletionSource();
        var begun = new TaskCompletionSource();
        var calls = 0;
        await StartAsync(async (_, _, _, _, _) =>
        {
            calls++;
            begun.SetResult();
            await release.Task;
            return 0;
        });

        var first = RunAsync();
        await begun.Task.WaitAsync(Cancel);
        var second = DaemonRunner.TryRunAsync(Build, _directory, Config, _secondOutput, _secondErrors, Cancel);
        while (_secondErrors.Length == 0)
        {
            await Task.Delay(10, Cancel);
        }

        await DaemonProtocol.SendAsync(Config.SocketPath, new DaemonRequest(DaemonProtocol.ProtocolVersion, "shutdown"),
            TimeSpan.FromSeconds(5), Cancel);
        Assert.Null(await second.WaitAsync(TimeSpan.FromSeconds(10), Cancel));
        release.SetResult();
        Assert.Equal(0, await first);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CancellingDoesNotWaitForAReaderThatStopped()
    {
        await StartAsync(async (_, _, output, _, cancel) =>
        {
            await output.WriteAsync("nobody reads this");
            await Task.Delay(Timeout.Infinite, cancel);
            return 0;
        });

        var limit = DaemonRunner.BlockedOutputLimit;
        DaemonRunner.BlockedOutputLimit = TimeSpan.FromMilliseconds(100);
        try
        {
            using var source = new CancellationTokenSource();
            var run = DaemonRunner.TryRunAsync(Build, _directory, Config, _blocked, _errors, source.Token);
            await _blocked.Reached.WaitAsync(Cancel);
            await source.CancelAsync();
            Assert.Equal(130, await run.WaitAsync(TimeSpan.FromSeconds(10), Cancel));
        }
        finally
        {
            DaemonRunner.BlockedOutputLimit = limit;
            _blocked.Release();
        }
    }

    [Fact]
    public async Task WithoutADaemonTheClientRunsTheCommand()
    {
        Assert.Null(await RunAsync());
        // A file is left where the socket was, and nobody listens.
        await File.WriteAllTextAsync(Config.SocketPath, "", Cancel);
        Assert.Null(await RunAsync());
        Assert.Equal(0, _errors.Length);
    }

    [Fact]
    public async Task ADaemonThatCannotStartDoesNotStopTheCommand()
    {
        var config = Config with { Mode = DaemonMode.Start, ExecutablePath = Path.Combine(_directory, "no-such-program") };
        Assert.Null(await DaemonRunner.TryRunAsync(Build, _directory, config, _output, _errors, Cancel));
        Assert.Contains("the daemon did not start, so this command runs without it", Encoding.UTF8.GetString(_errors.ToArray()),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledCommandIsCancelledEvenIfTheDaemonEnds()
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Config.SocketPath));
        listener.Listen(1);
        using var source = new CancellationTokenSource();
        var run = RunAsync(source.Token);
        using (var peer = await listener.AcceptAsync(Cancel))
        {
            await using var stream = new NetworkStream(peer);
            await ReadRequestAsync(stream);
            await source.CancelAsync();
            var asked = new byte[1];
            await stream.ReadExactlyAsync(asked, Cancel);
            Assert.Equal(DaemonRunner.CancelByte, asked[0]);
            // Half a frame: the daemon ended while it wrote.
            await stream.WriteAsync(new byte[] { 1, 5 }, Cancel);
        }

        Assert.Equal(130, await run);
    }

    [Fact]
    public async Task ACancellationMayComeTogetherWithTheRequest()
    {
        await StartAsync(async (_, _, _, _, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            return 0;
        });

        using var bytes = new MemoryStream();
        await bytes.WriteAsync(Request("x").ToBytes(), Cancel);
        bytes.WriteByte(DaemonRunner.CancelByte);
        using var socket = await ConnectAsync();
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(bytes.ToArray(), Cancel);
        DaemonFrame? frame;
        do
        {
            frame = await DaemonFrames.ReadAsync(stream, Cancel);
        }
        while (frame is { Kind: not DaemonFrameKind.Exit });

        Assert.Equal(new byte[] { 130, 0, 0, 0 }, frame!.Value.Payload.ToArray());
    }

    [Fact]
    public async Task ARequestArrivesAsItWasSent()
    {
        var sent = new DaemonRunRequest(
            "build", ["build", "", "//ş:a b", "two\nlines"], "/a directory/ü",
            new() { ["LINES"] = "one\ntwo=2", ["EMPTY"] = "", ["=C:"] = "C:\\x" }, new DaemonTerminal(true, 132, 43));
        var bytes = sent.ToBytes();
        // In one piece with a cancellation after it, and byte by byte.
        foreach (var size in new[] { bytes.Length + 1, 1 })
        {
            await using var stream = new Pieces([.. bytes, DaemonRunner.CancelByte], size);
            var (line, rest) = await DaemonProtocol.ReadLineAsync(stream, Cancel);
            Assert.True(DaemonRunRequest.IsBegunBy(line));
            var (got, trailing) = await DaemonRunRequest.ReadAsync(stream, line, rest, Cancel);
            Assert.Equal((sent.Build, sent.Directory, sent.Terminal), (got!.Build, got.Directory, got.Terminal));
            Assert.Equal(sent.Arguments, got.Arguments);
            Assert.Equal(sent.Environment, got.Environment);
            Assert.Equal(size == 1 ? [] : [DaemonRunner.CancelByte], trailing);
        }

        Assert.Throws<InvalidDataException>(() => (sent with { Directory = new string('x', DaemonProtocol.MaxLineBytes) }).ToBytes());
    }

    [Theory]
    [InlineData("run 1\n")] // No length.
    [InlineData("run 1 x\n")]
    [InlineData("run 1 -1\n")]
    [InlineData("run 1 4194305\n")] // Beyond the limit.
    [InlineData("run 1 99\nb\0")] // It ends early.
    [InlineData("abc\0")] // Too few strings.
    [InlineData("b\0/\00\080\024\0")]
    [InlineData("b\0/\00\080\024\00\0x")] // The last string has no end.
    [InlineData("b\0/\00\080\024\01\0")] // An argument is missing.
    [InlineData("b\0/\00\080\024\0x\0")] // The number of arguments is none.
    [InlineData("b\0/\00\0-1\024\00\0")] // Nor is the width.
    [InlineData("b\0/\00\080\024\00\0N\0")] // A variable without a value.
    public async Task AMalformedRequestIsRefusedAndTheDaemonGoesOn(string request)
    {
        await StartAsync((_, _, _, _, _) => Task.FromResult(0));
        using (var socket = await ConnectAsync())
        {
            await using var stream = new NetworkStream(socket);
            var text = request.StartsWith("run ", StringComparison.Ordinal) ? request : $"run 1 {request.Length}\n{request}";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text), Cancel);
            socket.Shutdown(SocketShutdown.Send);
            Assert.Null(await DaemonFrames.ReadAsync(stream, Cancel));
        }

        Assert.Equal(0, await RunAsync());
    }

    [Fact]
    public void TheThirdCtrlCEndsTheProcess()
    {
        using var cancel = new CancellationTokenSource();
        var presses = 0;
        Assert.True(Program.Interrupt(cancel, ref presses));
        Assert.True(cancel.IsCancellationRequested);
        Assert.True(Program.Interrupt(cancel, ref presses));
        Assert.False(Program.Interrupt(cancel, ref presses));

        // While tazel prompt has it, no press ends the process.
        var prompted = 0;
        Program.InterruptsGoTo(() => prompted++);
        Assert.True(Program.Interrupt(cancel, ref presses));
        Program.InterruptsGoTo(null);
        Assert.False(Program.Interrupt(cancel, ref presses));
        Assert.Equal(1, prompted);
    }

    [Fact]
    public void TheStampOfAFileThatIsNoAssemblyHasNoHeader()
    {
        var file = Path.Combine(_directory, "some.dll");
        Assert.Equal("", DaemonConfig.StampOf(file));

        // Too short, without the letters PE, and with a header that would begin behind the bytes that are read.
        var far = new byte[1024];
        far[0x3F] = 0xFF;
        foreach (var bytes in new[] { new byte[10], new byte[1024], far })
        {
            File.WriteAllBytes(file, bytes);
            File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch.AddSeconds(2));
            Assert.Equal($"{bytes.Length}-20000000-0", DaemonConfig.StampOf(file));
        }
    }

    [Fact]
    public async Task ARequestOfAnotherVersionIsDeclined()
    {
        await StartAsync((_, _, _, _, _) => Task.FromResult(0));
        using var socket = await ConnectAsync();
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Encoding.UTF8.GetBytes("run 999 0\n"), Cancel);
        Assert.Equal(DaemonFrameKind.Declined, (await DaemonFrames.ReadAsync(stream, Cancel))?.Kind);
    }

    // Gives at most size bytes for each read, as a socket may.
    private sealed class Pieces(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, size)], cancellationToken);
    }

    [Fact]
    public async Task OutputForAClientThatIsGoneIsDropped()
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Config.SocketPath));
        listener.Listen(1);
        using var socket = await ConnectAsync();
        (await listener.AcceptAsync(Cancel)).Dispose();
        await using var client = new NetworkStream(socket);
        DaemonRunner.RequestCancel(client);
        await using var stream = new DaemonFrameStream(client, DaemonFrameKind.Output, new System.Threading.Lock());
        // The first write may still fit into the buffer of the system.
        stream.Write(new byte[2 * DaemonFrames.MaxPayloadBytes]);
        stream.Write(new byte[1]);

        Assert.True(stream is { CanWrite: true, CanRead: false, CanSeek: false });
        Assert.Throws<NotSupportedException>(() => stream.Length);
        Assert.Throws<NotSupportedException>(() => stream.Position);
        Assert.Throws<NotSupportedException>(() => stream.Position = 1);
        Assert.Throws<NotSupportedException>(() => stream.SetLength(1));
        Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => stream.ReadExactly(new byte[1], 0, 1));
    }

    [Fact]
    public async Task WhatTheDaemonDeclinesIsLeftToTheClient()
    {
        await StartAsync((_, _, _, _, _) => throw new DaemonDeclinedException("no"));
        Assert.Null(await RunAsync());
        Assert.Null(await DaemonRunner.TryRunAsync(Build, _directory, Config with { Build = "another build" }, _output, _errors, Cancel));
        Assert.Null(await DaemonRunner.TryRunAsync(Build, _directory, Config with { Mode = DaemonMode.Off }, _output, _errors, Cancel));
        Assert.Null(await DaemonRunner.TryRunAsync(["version"], _directory, Config, _output, _errors, Cancel));
        Assert.Null(await DaemonRunner.TryRunAsync(Build, Path.Combine(_directory, "gone"), Config, _output, _errors, Cancel));
        Assert.Equal(0, _output.Length + _errors.Length);
    }

    [Theory]
    [InlineData(SocketError.ConnectionAborted, true)]
    [InlineData(SocketError.ConnectionReset, true)]
    [InlineData(SocketError.OperationAborted, true)]
    [InlineData(SocketError.Interrupted, true)]
    [InlineData(SocketError.TooManyOpenSockets, false)]
    [InlineData(SocketError.NotSocket, false)]
    public void OnlyAnErrorOfOneClientIsPassedOver(SocketError error, bool passedOver) =>
        Assert.Equal(passedOver, DaemonServer.IsOfOneClient(error));

    [Fact]
    public async Task AnErrorOfOneConnectionDoesNotEndTheDaemon()
    {
        var failures = new Queue<SocketError>([SocketError.OperationAborted, SocketError.ConnectionAborted]);
        await StartAsync((_, _, _, _, _) => Task.FromResult(0), server => server.Accept = async (listener, cancel) =>
        {
            if (failures.TryDequeue(out var error))
            {
                throw new SocketException((int)error);
            }

            return await listener.AcceptAsync(cancel);
        });
        Assert.Empty(failures);
        Assert.Equal(0, await RunAsync());
    }

    [Fact]
    public async Task AnyOtherErrorEndsTheDaemon()
    {
        using var server = new DaemonServer(Config, new Version(1, 2, 3), (_, _, _, _, _) => Task.FromResult(0))
        {
            Accept = (_, _) => throw new SocketException((int)SocketError.TooManyOpenSockets),
        };
        Assert.Equal(SocketError.TooManyOpenSockets, (await Assert.ThrowsAsync<SocketException>(() => server.RunAsync(Cancel))).SocketErrorCode);
        Assert.False(File.Exists(Config.SocketPath));
    }

    [Fact]
    public async Task AFaultEndsTheCommandAndNotTheDaemon()
    {
        var calls = 0;
        await StartAsync((_, _, _, _, _) => calls++ == 0 ? throw new InvalidOperationException("broken inside") : Task.FromResult(0));
        Assert.Equal(1, await RunAsync());
        Assert.Contains("broken inside", Encoding.UTF8.GetString(_errors.ToArray()), StringComparison.Ordinal);
        Assert.Equal(0, await RunAsync());
    }

    [Theory]
    [InlineData(new byte[0], true)] // It closed the connection without a word.
    [InlineData(new byte[] { 99, 0, 0, 0, 0 }, true)] // A kind nobody knows, such as the answer of an older daemon.
    [InlineData(new byte[] { 1, 255, 255, 255, 127 }, true)] // A length beyond the limit.
    [InlineData(new byte[] { 4, 0, 0, 0, 0 }, true)] // It ended while the command waited.
    [InlineData(new byte[] { 6, 0, 0, 0, 0 }, false)] // It ended before the first output, but after it had begun.
    [InlineData(new byte[] { 6, 0, 0, 0, 0, 1, 1, 0, 0, 0, 65, 1, 9 }, false)] // It ended in the middle of its output.
    public async Task ABrokenDaemonIsNoticed(byte[] answer, bool clientRunsIt)
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Config.SocketPath));
        listener.Listen(1);
        var run = RunAsync();
        using (var peer = await listener.AcceptAsync(Cancel))
        {
            await using var stream = new NetworkStream(peer);
            await ReadRequestAsync(stream);
            await stream.WriteAsync(answer, Cancel);
        }

        Assert.Equal(clientRunsIt ? null : 1, await run);
        Assert.Equal(!clientRunsIt, Encoding.UTF8.GetString(_errors.ToArray()).Contains("the daemon ended", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, "build")]
    [InlineData(true, "test", "//...", "--quiet")]
    [InlineData(true, "query", "//...")]
    [InlineData(false)]
    [InlineData(false, "run", "//:app")]
    [InlineData(true, "--color", "never", "build")]
    [InlineData(true, "--quiet", "test", "//...")]
    [InlineData(false, "--color", "never", "run", "//:app")]
    [InlineData(false, "run", "//:app", "--", "build")]
    [InlineData(false, "--color", "never", "run", "//:app", "--", "build")]
    [InlineData(false, "run", "//:app", "build")]
    [InlineData(false, "build", "--dotnet-settings", "x=1")]
    [InlineData(false, "build", "--dotnet-settings=x=1")]
    public void OnlySomeCommandsAreForTheDaemon(bool expected, params string[] arguments) =>
        Assert.Equal(expected, DaemonRunner.IsForDaemon(arguments));

    [Fact]
    public async Task DeclinedCommandReceivesDeclinedWithoutPrematureAccepted()
    {
        await StartAsync((_, _, _, _, _) => throw new DaemonDeclinedException("not for daemon"));

        using var socket = await ConnectAsync();
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Request("decline").ToBytes(), Cancel);
        var first = await DaemonFrames.ReadAsync(stream, Cancel);
        Assert.Equal(DaemonFrameKind.Declined, first?.Kind);
    }

    [Fact]
    public async Task DeclinedAfterAcceptedEmitsExitStatusInsteadOfDeclined()
    {
        await StartAsync((_, _, _, _, _) =>
        {
            DaemonServer.NotifyAccepted();
            throw new DaemonDeclinedException("too late to decline");
        });

        using var socket = await ConnectAsync();
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Request("build").ToBytes(), Cancel);
        var first = await DaemonFrames.ReadAsync(stream, Cancel);
        var second = await DaemonFrames.ReadAsync(stream, Cancel);
        Assert.Equal(DaemonFrameKind.Accepted, first?.Kind);
        Assert.Equal(DaemonFrameKind.Exit, second?.Kind);
    }

    [Fact]
    public async Task UnauthorizedPeerConnectionIsClosedImmediately()
    {
        await StartAsync((_, _, _, _, _) => Task.FromResult(0));
        _server!.PeerCheck = _ => false;

        using var socket = await ConnectAsync();
        await using var stream = new NetworkStream(socket);
        try
        {
            await stream.WriteAsync(Request("build").ToBytes(), Cancel);
            var frame = await DaemonFrames.ReadAsync(stream, Cancel);
            Assert.Null(frame);
        }
        catch (IOException)
        {
            // Server already closed the rejected connection before the client finished writing.
        }
    }

    [Fact]
    public async Task RunAsyncRejectsSymlinkDirectoryAndSocketPath()
    {
        var realDir = Directory.CreateDirectory(Path.Combine(_directory, "real")).FullName;
        var linkDir = Path.Combine(_directory, "link-dir");
        try
        {
            Directory.CreateSymbolicLink(linkDir, realDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var dirConfig = Config with { DirectoryPath = linkDir, SocketPath = Path.Combine(linkDir, "d.sock") };
        using var dirServer = new DaemonServer(dirConfig, new Version(0, 9, 0));
        await Assert.ThrowsAsync<IOException>(() => dirServer.RunAsync(Cancel));

        var realFile = Path.Combine(_directory, "target.txt");
        await File.WriteAllTextAsync(realFile, "x", Cancel);
        var sockLink = Path.Combine(_directory, "sym.sock");
        File.CreateSymbolicLink(sockLink, realFile);
        var sockConfig = Config with { SocketPath = sockLink };
        using var sockServer = new DaemonServer(sockConfig, new Version(0, 9, 0));
        await Assert.ThrowsAsync<IOException>(() => sockServer.RunAsync(Cancel));
    }

    [Fact]
    public async Task ProgramLeavesOtherCommandsAndRuntimeSettingsToTheClient()
    {
        using var output = new StringWriter();
        var terminal = new DaemonTerminal(false, 80, 24);
        await Assert.ThrowsAsync<DaemonDeclinedException>(() => Program.RunForClientAsync(["version"], _directory, output, terminal, Cancel));
        await File.WriteAllTextAsync(Path.Combine(_directory, "MODULE.csx"), "", Cancel);
        await File.WriteAllTextAsync(Path.Combine(_directory, "tazel_options.txt"), "dotnet-settings: [ \"GCHeapHardLimit=512M\" ];\n", Cancel);
        await Assert.ThrowsAsync<DaemonDeclinedException>(() => Program.RunForClientAsync(Build, _directory, output, terminal, Cancel));
        // Not even a warning of the command line: the client says it when it runs the command.
        await Assert.ThrowsAsync<DaemonDeclinedException>(() =>
            Program.RunForClientAsync(["build", "//...", "--no-cache"], _directory, output, terminal, Cancel));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task MistakesOfTheUserAreReportedByTheDaemonToo()
    {
        using var output = new StringWriter();
        var terminal = new DaemonTerminal(false, 80, 24);
        Assert.NotEqual(0, await Program.RunForClientAsync(["build", "--no-such-option"], _directory, output, terminal, Cancel));
        Assert.Contains("no-such-option", output.ToString(), StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(_directory, "MODULE.csx"), "", Cancel);
        await File.WriteAllTextAsync(Path.Combine(_directory, "tazel_options.txt"), "no-such-option: 1;\n", Cancel);
        Assert.NotEqual(0, await Program.RunForClientAsync(Build, _directory, output, terminal, Cancel));
        Assert.Contains("tazel_options.txt", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AReporterDrawsForTheClientsTerminal()
    {
        using var writer = new StringWriter();
        var wide = Reporter.CreateConsole(When.Always, writer, new DaemonTerminal(true, 123, 40));
        Assert.Equal(123, wide.Profile.Width);
        var piped = Reporter.CreateConsole(When.Auto, writer, new DaemonTerminal(false, 123, 40));
        Assert.Equal(4096, piped.Profile.Width);
        Assert.False(piped.Profile.Capabilities.Ansi);
        Assert.Equal(new DaemonTerminal(true, 123, 40), DaemonTerminal.Of(false, () => (123, 40)));
        Assert.Equal(new DaemonTerminal(true, 80, 24), DaemonTerminal.Of(false, () => throw new IOException("no console")));
        Assert.False(DaemonTerminal.Of(true, () => (123, 40)).IsTerminal);
        var unknown = new DaemonTerminal(true, 0, 0).For(writer);
        unknown.SetEncoding(Encoding.UTF8);
        Assert.True(unknown is { IsTerminal: true, Width: 80, Height: 24 });
        Assert.NotNull(new DaemonDeclinedException().Message);
    }

    /// <summary>Standard output whose reader has stopped.</summary>
    private sealed class BlockedStream : MemoryStream
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new();

        public Task Reached => _reached.Task;

        public void Release() => _release.TrySetResult();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _reached.TrySetResult();
            _release.Task.Wait();
        }
    }

    private async Task StartAsync(DaemonCommandRunner command, Action<DaemonServer>? change = null)
    {
        _server = new DaemonServer(Config, new Version(1, 2, 3), command);
        change?.Invoke(_server);
        _running = _server.RunAsync(_stop.Token);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (await DaemonClient.TryStatusAsync(Config, Cancel) is null)
        {
            if (_running.IsCompleted)
            {
                // Its own error says more than that there is no daemon.
                await _running;
            }

            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "the daemon runs, but does not answer");
            await Task.Delay(10, Cancel);
        }
    }

    private Task<int?> RunAsync(CancellationToken? cancel = null) =>
        DaemonRunner.TryRunAsync(Build, _directory, Config, _output, _errors, cancel ?? Cancel);

    private DaemonRunRequest Request(string value) =>
        new(Config.Build, Build, _directory, new() { ["TAZEL_TEST_CLIENT"] = value }, new DaemonTerminal(false, 80, 24));

    private static async Task<DaemonRunRequest?> ReadRequestAsync(Stream stream)
    {
        var (line, rest) = await DaemonProtocol.ReadLineAsync(stream, Cancel);
        Assert.True(DaemonRunRequest.IsBegunBy(line));
        return (await DaemonRunRequest.ReadAsync(stream, line, rest, Cancel)).Request;
    }

    private async Task SendAsync(string value)
    {
        using var socket = await ConnectAsync();
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Request(value).ToBytes(), Cancel);
        Assert.Equal(DaemonFrameKind.Accepted, (await DaemonFrames.ReadAsync(stream, Cancel))?.Kind);
        Assert.Equal(DaemonFrameKind.Exit, (await DaemonFrames.ReadAsync(stream, Cancel))?.Kind);
    }

    private async Task<Socket> ConnectAsync()
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Config.SocketPath), Cancel);
        return socket;
    }
}
