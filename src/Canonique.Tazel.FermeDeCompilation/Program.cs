// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.FermeDeCompilation.Server;
using Microsoft.AspNetCore.Hosting;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary>
/// <c>tazel-ferme</c>, which <c>tazel ferme</c> starts: <c>serve</c>, <c>token-create</c>, <c>token-list</c> or
/// <c>token-revoke</c>, then the settings as <c>name=value</c>. A server stops at the end of its standard input, which is
/// how it goes when the <c>tazel</c> that started it is no more.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] arguments)
    {
        using var stop = new CancellationTokenSource();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }

        using var interrupted = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        var input = Console.OpenStandardInput();
        await using (input.ConfigureAwait(false))
        {
            return await RunAsync(arguments, input, Console.Out, Console.Error, stop.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one command and returns its exit code: 0, 1 for what failed, 2 for a wrong setting.</summary>
    internal static async Task<int> RunAsync(string[] arguments, Stream input, TextWriter output, TextWriter errors, CancellationToken stop)
    {
        try
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var argument in arguments.Skip(1))
            {
                var equals = argument.IndexOf('=', StringComparison.Ordinal);
                values[argument[..Math.Max(equals, 0)]] = argument[(equals + 1)..];
            }

            switch (arguments.FirstOrDefault())
            {
                case "serve":
                    await ServeAsync(ServeSettings.From(values), input, output, stop).ConfigureAwait(false);
                    return 0;
                case "token-create":
                    var scopes = TokenFile.ParseScopes(values.GetValueOrDefault("scopes", "cache-read"))
                        ?? throw new SettingException($"scopes: '{values["scopes"]}' is not one of cache-read, cache-write, execute and worker, or several with commas");
                    var token = Tokens(values, make: true).Create(values.GetValueOrDefault("name", ""), scopes, TimeProvider.System.GetUtcNow());
                    await output.WriteLineAsync(token).ConfigureAwait(false);
                    await errors.WriteLineAsync("This token is shown once; the Ferme keeps only its SHA-256.").ConfigureAwait(false);
                    return 0;
                case "token-list":
                    foreach (var entry in Tokens(values).Read())
                    {
                        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                            $"{entry.Name}\t{TokenFile.NamesOf(entry.Scopes)}\t{entry.Created:yyyy-MM-dd'T'HH:mm:ss'Z'}")).ConfigureAwait(false);
                    }

                    return 0;
                case "token-revoke":
                    var name = values.GetValueOrDefault("name", "");
                    if (Tokens(values).Revoke(name))
                    {
                        return 0;
                    }

                    throw new SettingException($"there is no token named '{name}'");
                default:
                    throw new SettingException("tazel starts this program: tazel ferme serve");
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stopped before it listened, which is no failure either.
            return 0;
        }
        catch (SettingException error)
        {
            await errors.WriteLineAsync($"tazel ferme: {error.Message}").ConfigureAwait(false);
            return 2;
        }
        catch (Exception error) when (error is StoreException or IOException or UnauthorizedAccessException or InvalidDataException or SocketException)
        {
            await errors.WriteLineAsync($"tazel ferme: {error.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static TokenFile Tokens(Dictionary<string, string> values, bool make = false)
    {
        var directory = ServeSettings.DirectoryOf(values);
        if (make)
        {
            FermeStore.MakeDirectory(directory);
        }

        return new TokenFile(Path.Combine(directory, "tokens"));
    }

    private static async Task ServeAsync(ServeSettings settings, Stream input, TextWriter output, CancellationToken stop)
    {
        var tls = settings.LoadCertificate();
        using var certificate = tls?.Certificate;
        using var store = FermeStore.Open(settings.Ferme.Directory, settings.Ferme.Limits);
        foreach (var listener in settings.Listeners)
        {
            if (listener.Scheme == "grpc+unix")
            {
                await RemoveDeadSocketAsync(listener.AbsolutePath, stop).ConfigureAwait(false);
            }
        }

        var app = FermeServer.Create(settings.Ferme, store,
            web => web.ConfigureKestrel(kestrel =>
            {
                foreach (var listener in settings.Listeners)
                {
                    FermeServer.Listen(kestrel, listener, tls);
                }
            }));
        await using (app.ConfigureAwait(false))
        {
            await app.StartAsync(stop).ConfigureAwait(false);
            var held = store.Statistics;
            var addresses = string.Join(", ", settings.Listeners);
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"The Ferme listens at {addresses}, with {held.Blobs} blobs and {held.Results} results in {settings.Ferme.Directory}")).ConfigureAwait(false);
            await output.FlushAsync(stop).ConfigureAwait(false);
            await EndOfAsync(input, stop).ConfigureAwait(false);
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    // Until the input ends or stop is asked for.
    private static async Task EndOfAsync(Stream input, CancellationToken stop)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = stop.Register(() => stopped.TrySetResult()).ConfigureAwait(false);
        // A read of a console cannot be cancelled everywhere, so the wait does not depend on it.
        var ended = Task.Run(async () =>
        {
            var buffer = new byte[256];
            while (await input.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false) > 0)
            {
                // Nobody says anything to a server here.
            }
        }, CancellationToken.None);
        await Task.WhenAny(ended, stopped.Task).ConfigureAwait(false);
    }

    // A server that was killed leaves its socket behind, and nobody can listen at a file that is there.
    private static async Task RemoveDeadSocketAsync(string path, CancellationToken stop)
    {
        if (!File.Exists(path))
        {
            return;
        }

        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(path), stop).ConfigureAwait(false);
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionRefused or SocketError.NotSocket)
        {
            if (!IsSocket(path))
            {
                throw new IOException($"{path} is a file and no socket; it stays as it is", error);
            }

            File.Delete(path);
            return;
        }

        throw new IOException($"something listens at {path} already");
    }

    // What opening a socket gives: ENXIO on Linux, EOPNOTSUPP on macOS and on the BSDs. Opening gives none of the others'
    // numbers on any of them.
    private static readonly int[] SocketOpened = [6, 102, 45];

    // Connecting to a file that is no socket is refused as well (macOS: NotSocket), and that file is somebody's. A socket
    // cannot be opened, and only the system's own error for that counts: a file another process has locked fails as well.
    private static bool IsSocket(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }

        try
        {
            File.OpenHandle(path).Dispose();
            return false;
        }
        catch (IOException error)
        {
            return SocketOpened.Contains(error.HResult);
        }
    }
}
