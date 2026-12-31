// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Cli;
using Canonique.Tazel.Dsl.Options;
using Canonique.Tazel.FermeDeCompilation.Server;
using Canonique.Tazel.Output;
using Canonique.Tazel.Reapi;
using Xunit;
using Server = Canonique.Tazel.FermeDeCompilation.Program;

namespace Canonique.Tazel.Tests;

/// <summary><c>tazel ferme</c>, its settings, and the program it starts (#148).</summary>
[Collection("environment")]
public sealed class FermeCommandTests : IDisposable
{
    // Short: the path of a Unix socket has at most about a hundred bytes.
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tf-" + Guid.NewGuid().ToString("N")[..8]);

    public FermeCommandTests() => Directory.CreateDirectory(_root);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TheCommandLineIsReadStrictly()
    {
        var serve = Assert.IsType<FermeCommand>(CommandLine.Parse(["ferme", "serve", "--listen=grpc://[::1]:1", "--anonymous", "cache-read,cache-write", "--options-file", "f"]));
        Assert.Equal("serve", serve.Action);
        Assert.Equal("--options-file does nothing and is removed in Tazel 1.0.0; the settings belong in $TAZEL_HOME/User/ferme_settings.txt", Assert.Single(serve.Warnings));
        Assert.Equal(new Dictionary<string, string> { ["listen"] = "grpc://[::1]:1", ["anonymous"] = "cache-read,cache-write" }, serve.Settings);
        var create = Assert.IsType<FermeCommand>(CommandLine.Parse(["ferme", "token", "create", "ci", "--scopes", "cache-write", "--directory", "d"]));
        Assert.Equal("token-create", create.Action);
        Assert.Equal(new Dictionary<string, string> { ["directory"] = "d", ["scopes"] = "cache-write", ["name"] = "ci" }, create.Settings);

        foreach (var (line, message) in new[]
                 {
                     ("ferme", "tazel ferme takes serve"),
                     ("ferme serv", "did you mean serve?"),
                     ("ferme token", "tazel ferme takes serve"),
                     ("ferme token create", "takes the name of one token"),
                     ("ferme token revoke a b", "tazel ferme takes serve"),
                     ("ferme serve --scopes cache-read", "--scopes belongs to tazel ferme token create"),
                     ("ferme token list --listen x", "--listen belongs to tazel ferme serve"),
                     ("ferme worker --listen x", "--listen belongs to tazel ferme serve"),
                     ("ferme serve --slots 2", "--slots belongs to tazel ferme worker"),
                     ("ferme token list --instance x", "--instance belongs to tazel ferme serve and tazel ferme worker"),
                     ("build --listen x", "--listen"),
                 })
        {
            Assert.Contains(message, Assert.Throws<CommandLineException>(() => CommandLine.Parse(line.Split(' '))).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheFileGivesWhatTheCommandLineDoesNot()
    {
        using var home = new EnvironmentVariable("TAZEL_HOME", _root);
        var file = Path.Combine(_root, "User", "ferme_options.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """
            # The Ferme of this machine.
            listen: "grpcs://0.0.0.0:8980";
            certificate: 'ferme.pem';
            max-size: 20G;
            instance: main
            """);
        var command = new FermeCommand(CommandLine.Parse(["ferme", "token", "list"]).Output, "serve",
            new Dictionary<string, string> { ["max-size"] = "5G", ["certificate-key"] = "ferme.key" });
        var arguments = new FermeCommands(Reporter(), _root, new Version(1, 0, 0)).Arguments(command);
        Assert.Equal("serve", arguments[0]);
        Assert.Contains("listen=grpcs://0.0.0.0:8980", arguments);
        Assert.Contains("max-size=5G", arguments);
        Assert.Contains("instance=main", arguments);
        // A path of the file is beside it; one of the command line below the current directory.
        Assert.Contains($"certificate={Path.Combine(_root, "User", "ferme.pem")}", arguments);
        Assert.Contains($"certificate-key={Path.Combine(_root, "ferme.key")}", arguments);
        Assert.Single(arguments, argument => argument.StartsWith("directory=", StringComparison.Ordinal));

        // One of an included file is beside that file.
        Directory.CreateDirectory(Path.Combine(_root, "User", "tls"));
        File.WriteAllText(Path.Combine(_root, "User", "tls", "files.txt"), "certificate: 'c.pem';\n");
        File.WriteAllText(file, ".include \"tls/files.txt\"\ncertificate-key: 'k.pem';\n");
        var settings = FermeOptionsFile.Server.Read(file);
        Assert.EndsWith(Path.Combine("User", "tls", "c.pem"), settings["certificate"], StringComparison.Ordinal);
        Assert.Equal(Path.Combine(_root, "User", "k.pem"), settings["certificate-key"]);
    }

    [Theory]
    [InlineData("max-sise: 5G;", "did you mean max-size?")]
    [InlineData("colour: red;", "the settings are directory, listen")]
    [InlineData("\"listen\": x;", "is not a setting")]
    [InlineData("listen", "expected ':' after listen")]
    [InlineData("listen \"x\";", "expected ':' after listen")]
    [InlineData("listen:", "expected a value for listen")]
    [InlineData("listen: ;", "expected a value for listen")]
    [InlineData("instance: a max-size: 1G;", "expected ';' after the value of instance")]
    [InlineData("instance: a; instance: b;", "instance is set twice")]
    [InlineData("listen: grpcs://x;", "has no meaning here")]
    [InlineData(null, "could not be read")]
    public void AFileThatIsWrongIsRefusedWithItsPlace(string? text, string message)
    {
        var file = Path.Combine(_root, "ferme_options.txt");
        if (text is not null)
        {
            File.WriteAllText(file, text);
        }

        var error = Assert.Throws<TazelOptionsException>(() => FermeOptionsFile.Server.Read(file));
        Assert.Contains(message, error.Message + error.Diagnostic?.Help, StringComparison.Ordinal);
        Assert.Contains("ferme_options.txt", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "needs an address")]
    [InlineData("listen=grpc+unix:///s execution=yes", "execution: 'yes' is not true or false")]
    [InlineData("listen=grpc://0.0.0.0:80 anonymous=cache-read execution=true", "execution takes one from each")]
    [InlineData("listen=http://0.0.0.0:80", "listen: 'http://0.0.0.0:80' is not")]
    [InlineData("listen=grpc://example.com:80", "is not grpcs://")]
    [InlineData("listen=grpc://0.0.0.0", "is not grpcs://")]
    [InlineData("listen=grpc://0.0.0.0:80/path", "is not grpcs://")]
    [InlineData("listen=grpc+unix://host/path", "is not grpcs://")]
    [InlineData("listen=grpc://0.0.0.0:80", "has no TLS")]
    [InlineData("listen=grpcs://0.0.0.0:80", "needs both")]
    [InlineData("listen=grpcs://0.0.0.0:80 certificate=/c", "needs both")]
    [InlineData("listen=grpc+unix:///s certificate=/c", "belong to an address with grpcs://")]
    [InlineData("listen=grpc+unix:///s anonymous=all", "anonymous: 'all' is not")]
    [InlineData("listen=grpc+unix:///s max-size=5X", "max-size: '5X' is not a size")]
    [InlineData("listen=grpc+unix:///s max-size=0", "is not a size")]
    [InlineData("listen=grpc+unix:///s max-size=9999999999T", "is not a size")]
    [InlineData("listen=grpc+unix:///s max-size=", "is not a size")]
    [InlineData("listen=grpc+unix:///s max-size=1G max-blob-size=2G", "larger than max-size")]
    [InlineData("listen=grpc+unix:///s instance=a//b", "instance: 'a//b' is not")]
    [InlineData("listen=grpc+unix:///s instance=a/blobs", "instance: 'a/blobs' is not")]
    [InlineData("listen=grpc+unix:///s directory=here", "directory has to be a full path")]
    public async Task ASettingThatIsWrongIsSaidBeforeAnythingIsMade(string settings, string message)
    {
        var words = settings.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var directory = Path.Combine(_root, "store");
        var given = words.Any(word => word.StartsWith("directory=", StringComparison.Ordinal)) ? words : [.. words, $"directory={directory}"];
        var (code, output, errors) = await RunAsync(["serve", .. given]);
        Assert.Equal((2, ""), (code, output));
        Assert.Contains(message, errors, StringComparison.Ordinal);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void SizesHaveTheirDefaults()
    {
        ServeSettings From(params string[] sizes) => ServeSettings.From(new Dictionary<string, string>(
            sizes.Select(size => size.Split('=')).Select(pair => KeyValuePair.Create(pair[0], pair[1])))
        { ["listen"] = "grpc+unix:///s", ["directory"] = _root });
        Assert.Equal((10L << 30, 4L << 30), (From().Ferme.Limits.MaxBytes, From().Ferme.Limits.MaxBlobBytes));
        Assert.Equal((1L << 30, 1L << 30), (From("max-size=1G").Ferme.Limits.MaxBytes, From("max-size=1G").Ferme.Limits.MaxBlobBytes));
        var both = From("max-size=2T", "max-blob-size=700").Ferme.Limits;
        Assert.Equal((2L << 40, 700L), (both.MaxBytes, both.MaxBlobBytes));
        var exactBytes = From("max-size=2T", "max-blob-size=700B").Ferme.Limits;
        Assert.Equal((2L << 40, 700), (exactBytes.MaxBytes, exactBytes.MaxBlobBytes));
    }

    [Fact]
    public async Task TokensAreMadeListedAndRevoked()
    {
        var directory = $"directory={Path.Combine(_root, "store")}";
        var (code, token, errors) = await RunAsync(["token-create", directory, "name=ci", "scopes=cache-read,cache-write"]);
        Assert.Equal(0, code);
        Assert.StartsWith(TokenFile.Prefix, token, StringComparison.Ordinal);
        Assert.Contains("shown once", errors, StringComparison.Ordinal);
        Assert.Equal((2, "", "tazel ferme: there is a token named 'ci' already; revoke it first" + Environment.NewLine), await RunAsync(["token-create", directory, "name=ci"]));
        Assert.Equal(2, (await RunAsync(["token-create", directory, "name=x", "scopes=all"])).Code);

        var list = await RunAsync(["token-list", directory]);
        Assert.StartsWith("ci\tcache-read,cache-write\t20", list.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(token.Trim(), list.Output, StringComparison.Ordinal);
        Assert.Equal(2, (await RunAsync(["token-revoke", directory, "name=other"])).Code);
        Assert.Equal(0, (await RunAsync(["token-revoke", directory, "name=ci"])).Code);
        Assert.Equal((0, ""), ((await RunAsync(["token-list", directory])).Code, (await RunAsync(["token-list", directory])).Output));

        await File.WriteAllTextAsync(Path.Combine(_root, "store", "tokens"), "nonsense\n", Cancel);
        Assert.Equal(1, (await RunAsync(["token-list", directory])).Code);
        Assert.Equal(2, (await RunAsync([])).Code);
    }

    [Fact]
    public async Task TwoChangesOfTheTokensDoNotMix()
    {
        var store = Path.Combine(_root, "store");
        Directory.CreateDirectory(store);
        using var other = new FileStream(Path.Combine(store, "tokens.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var (code, _, errors) = await RunAsync(["token-revoke", $"directory={store}", "name=ci"]);
        Assert.Equal(1, code);
        Assert.Contains("cannot be changed now", errors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheServerSpeaksTlsUntilItsInputEnds()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var (certificate, keyFile) = (Path.Combine(_root, "c.pem"), Path.Combine(_root, "k.pem"));
        await File.WriteAllTextAsync(certificate, made.ExportCertificatePem(), Cancel);
        await File.WriteAllTextAsync(keyFile, key.ExportPkcs8PrivateKeyPem(), Cancel);
        var port = FreePort();
        var store = Path.Combine(_root, "store");
        var token = (await RunAsync(["token-create", $"directory={store}", "name=ci"])).Output.Trim();

        await using var server = await RunningAsync(
            $"listen=grpcs://127.0.0.1:{port}", $"certificate={certificate}", $"certificate-key={keyFile}", $"directory={store}");
        Assert.Contains($"grpcs://127.0.0.1:{port}", server.Greeting, StringComparison.Ordinal);
        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                // Exactly the certificate made above.
                RemoteCertificateValidationCallback = (_, seen, _, _) => seen?.GetCertHashString(HashAlgorithmName.SHA256) == made.GetCertHashString(HashAlgorithmName.SHA256),
            },
        };
        using (var client = new ReapiClient(GrpcChannel.For(new Uri($"grpcs://127.0.0.1:{port}"), token, handler: handler), ""))
        {
            Assert.True((await client.CapabilitiesAsync(Cancel)).HasCache);
        }

        // A second server over the same directory.
        var second = await RunAsync(["serve", $"listen=grpc+unix://{_root}/s", $"directory={store}"]);
        Assert.Equal(1, second.Code);
        Assert.Contains("open in another process", second.Errors, StringComparison.Ordinal);
        Assert.Equal(0, await server.StopAsync());

        // Files that are no certificate, no key, the key of another certificate, damaged, or not there.
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (another, damaged) = (Path.Combine(_root, "a.pem"), Path.Combine(_root, "d.pem"));
        await File.WriteAllTextAsync(another, otherKey.ExportPkcs8PrivateKeyPem(), Cancel);
        await File.WriteAllTextAsync(damaged, "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n", Cancel);
        foreach (var (chain, secret) in new[] { (keyFile, certificate), (certificate, certificate), (certificate, another), (damaged, keyFile), (_root + "/none", keyFile) })
        {
            var wrong = await RunAsync(["serve", $"listen=grpcs://127.0.0.1:{port}", $"certificate={chain}", $"certificate-key={secret}", $"directory={store}"]);
            Assert.Equal(2, wrong.Code);
            Assert.Contains("cannot be used", wrong.Errors, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ASocketOfADeadServerIsReplacedAndNothingElse()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the path of a socket is written otherwise there");
        var (socket, store) = (Path.Combine(_root, "s"), $"directory={Path.Combine(_root, "store")}");
        await File.WriteAllTextAsync(socket, "", Cancel);
        var refused = await RunAsync(["serve", $"listen=grpc+unix://{socket}", store]);
        Assert.Equal(1, refused.Code);
        Assert.Contains("no socket", refused.Errors, StringComparison.Ordinal);
        Assert.True(File.Exists(socket));

        // Nor is a file another program has locked, which cannot be opened either.
        await using (new FileStream(socket, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = await RunAsync(["serve", $"listen=grpc+unix://{socket}", store]);
            Assert.Equal(1, locked.Code);
            Assert.Contains("no socket", locked.Errors, StringComparison.Ordinal);
            Assert.True(File.Exists(socket));
        }

        File.Delete(socket);

        using (var dead = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            // Moved, since .NET removes the file of a socket it closes, and a process that is killed does not.
            dead.Bind(new UnixDomainSocketEndPoint(socket + "0"));
            File.Move(socket + "0", socket);
        }

        await using var server = await RunningAsync($"listen=grpc+unix://{socket}", store, "anonymous=cache-read,cache-write");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(socket));
        }

        using (var client = new ReapiClient(GrpcChannel.For(new Uri($"grpc+unix://{socket}"), null), ""))
        {
            await client.UploadAsync([Blob.Of([1, 2, 3])], Cancel);
        }

        var other = await RunAsync(["serve", $"listen=grpc+unix://{socket}", $"directory={Path.Combine(_root, "other")}"]);
        Assert.Equal(1, other.Code);
        Assert.Contains("listens at", other.Errors, StringComparison.Ordinal);
        Assert.Equal(0, await server.StopAsync());
    }

    [Fact]
    public async Task AServerStoppedBeforeItListensEndsQuietly()
    {
        using var errors = new StringWriter();
        var code = await Server.RunAsync(["serve", $"listen=grpc://127.0.0.1:{FreePort()}", "anonymous=cache-read", $"directory={Path.Combine(_root, "store")}"],
            Stream.Null, TextWriter.Null, errors, new CancellationToken(canceled: true));
        Assert.Equal((0, ""), (code, errors.ToString()));
    }

    [Fact]
    public async Task TazelStartsTheProgramAndStopsIt()
    {
        var store = Path.Combine(_root, "store");
        var commands = new FermeCommands(Reporter(), _root, new Version(1, 0, 0));
        FermeCommand Command(params string[] line) => Assert.IsType<FermeCommand>(CommandLine.Parse(["ferme", .. line, "--directory", store]));
        using var home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_root, "home"));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var port = FreePort();
        var serving = commands.RunAsync(Command("serve", "--listen", $"grpc://127.0.0.1:{port}", "--anonymous", "cache-read"), stop.Token);
        using var client = new ReapiClient(GrpcChannel.For(new Uri($"grpc://127.0.0.1:{port}"), null), "");
        for (var tries = 0; ; tries++)
        {
            try
            {
                Assert.True((await client.CapabilitiesAsync(Cancel)).HasCache);
                break;
            }
            catch (GrpcException error) when (error.Code == GrpcStatusCode.Unavailable && tries < 300 && !serving.IsCompleted)
            {
                await Task.Delay(100, Cancel);
            }
        }

        await stop.CancelAsync();
        Assert.Equal(0, await serving);
        Assert.Equal(2, await commands.RunAsync(Command("serve"), Cancel));
    }

    // Both starts are of one process, as in a container, where the number of the process is the same every time.
    [Fact]
    public async Task AServerWithAWorkerOfItsOwnStartsAgainAndLeavesNoToken()
    {
        using var home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_root, "home"));
        var store = await OwnWorkerAsync();
        for (var start = 0; start < 2; start++)
        {
            var given = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var commands = new FermeCommands(Reporter(), _root, new Version(1, 0, 0))
            {
                RunWorker = async (settings, cancel) =>
                {
                    given.SetResult(settings);
                    await Task.Delay(Timeout.Infinite, cancel);
                    return 0;
                },
            };
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
            var serving = commands.RunAsync(Assert.IsType<FermeCommand>(CommandLine.Parse(["ferme", "serve", "--instance", "team"])), stop.Token);
            await Task.WhenAny(serving, given.Task);
            var worker = await given.Task.WaitAsync(TimeSpan.FromSeconds(1), Cancel);

            // The worker gets the instance of the command line, and a token that the server takes.
            Assert.Equal("team", worker["instance"]);
            var token = (await File.ReadAllTextAsync(worker["token-file"], Cancel)).Trim();
            using (var client = new ReapiClient(GrpcChannel.For(new Uri(worker["server"]), token), "team"))
            {
                Assert.True((await client.CapabilitiesAsync(Cancel)).HasCache);
            }

            Assert.Contains("\tworker\t", (await RunAsync(["token-list", $"directory={store}"])).Output, StringComparison.Ordinal);
            await stop.CancelAsync();
            Assert.Equal(0, await serving);
            await AssertNoTokenAsync(store);
        }
    }

    [Fact]
    public async Task AServerWhoseWorkerCannotRunStopsAndSaysWhy()
    {
        using var home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_root, "home"));
        var store = await OwnWorkerAsync();
        var serve = Assert.IsType<FermeCommand>(CommandLine.Parse(["ferme", "serve"]));

        var error = await Assert.ThrowsAsync<IOException>(() => new FermeCommands(Reporter(), _root, new Version(1, 0, 0))
        {
            RunWorker = (_, _) => throw new IOException("there is no KVM here"),
        }.RunAsync(serve, Cancel));
        Assert.Equal("there is no KVM here", error.Message);
        await AssertNoTokenAsync(store);

        Assert.Equal(3, await new FermeCommands(Reporter(), _root, new Version(1, 0, 0)) { RunWorker = (_, _) => Task.FromResult(3) }.RunAsync(serve, Cancel));
        await AssertNoTokenAsync(store);
    }

    private async Task<string> OwnWorkerAsync()
    {
        var store = Path.Combine(_root, "store");
        Directory.CreateDirectory(Path.Combine(_root, "home", "User"));
        await File.WriteAllTextAsync(Path.Combine(_root, "home", "User", "ferme_settings.txt"),
            $"[Ferme]\nListen=grpc+unix://{Path.Combine(_root, "f.sock")}\n[Ferme.Storage]\nDirectory={store}\n[Worker]\nSlots=1\n", Cancel);
        return store;
    }

    private static async Task AssertNoTokenAsync(string store)
    {
        Assert.Equal("", (await RunAsync(["token-list", $"directory={store}"])).Output);
        Assert.Empty(Directory.GetFiles(store, "internal-worker-*.token"));
    }

    // Without execution there is nothing for a worker to do, whoever says so.
    [Fact]
    public async Task AServerThatRunsNoActionsStartsNoWorker()
    {
        using var home = new EnvironmentVariable("TAZEL_HOME", Path.Combine(_root, "home"));
        var store = await OwnWorkerAsync();
        using var said = new StringWriter();
        using var reporter = new Reporter(MessageFormat.ScriptFriendlyStdio, said, When.Never, quiet: false, When.Never);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        var serving = new FermeCommands(reporter, _root, new Version(1, 0, 0)).RunAsync(
            Assert.IsType<FermeCommand>(CommandLine.Parse(["ferme", "serve", "--execution", "false"])), stop.Token);
        while (!File.Exists(Path.Combine(_root, "f.sock")) && !serving.IsCompleted)
        {
            await Task.Delay(50, Cancel);
        }

        Assert.Contains("is not started, since the server runs no actions", said.ToString(), StringComparison.Ordinal);
        Assert.Equal("", (await RunAsync(["token-list", $"directory={store}"])).Output);
        await stop.CancelAsync();
        Assert.Equal(0, await serving);
    }

    [Fact]
    public void TazelItselfNeedsNoAspNetCore()
    {
        var settings = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "tazel.runtimeconfig.json"));
        Assert.Contains("Microsoft.NETCore.App", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("AspNetCore", settings, StringComparison.Ordinal);
        Assert.Contains("Microsoft.AspNetCore.App", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "tazel-ferme.runtimeconfig.json")), StringComparison.Ordinal);
    }

    private static Reporter Reporter() => new(MessageFormat.ScriptFriendlyStdio, TextWriter.Null, When.Never, true, When.Never);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<(int Code, string Output, string Errors)> RunAsync(string[] arguments)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var code = await Server.RunAsync(arguments, Stream.Null, output, errors, Cancel);
        return (code, output.ToString(), errors.ToString());
    }

    private static async Task<Running> RunningAsync(params string[] settings)
    {
        var running = new Running(["serve", .. settings]);
        await running.UpAsync();
        return running;
    }

    // A server in this process, whose input stays open until it is stopped.
    private sealed class Running : IAsyncDisposable
    {
        private readonly System.IO.Pipelines.Pipe _input = new();
        private readonly StringWriter _output = new();
        private readonly StringWriter _errors = new();
        private readonly Task<int> _server;

        public Running(string[] arguments) =>
            _server = Server.RunAsync(arguments, _input.Reader.AsStream(), TextWriter.Synchronized(_output), _errors, CancellationToken.None);

        public string Greeting => _output.ToString();

        public async Task UpAsync()
        {
            while (!Greeting.Contains("listens", StringComparison.Ordinal))
            {
                Assert.False(_server.IsCompleted, _errors.ToString());
                await Task.Delay(20, Cancel);
            }
        }

        public async Task<int> StopAsync()
        {
            await _input.Writer.CompleteAsync();
            return await _server;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            await _output.DisposeAsync();
            await _errors.DisposeAsync();
        }
    }
}
