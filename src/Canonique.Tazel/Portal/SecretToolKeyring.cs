// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.Portal;

/// <summary>
/// The keyring of a Linux desktop (freedesktop Secret Service), through <c>secret-tool</c> of libsecret. A token goes to it
/// on its standard input, never as an argument, which other users of the machine could see.
/// </summary>
/// <param name="program">The program to run.</param>
/// <param name="patience">How long it may take. A locked keyring asks its owner for a password, which takes a while.</param>
internal sealed class SecretToolKeyring(string program, TimeSpan patience) : IRegistryKeyring
{
    private const string ServiceName = OsRegistryKeyring.ServiceName;

    public string? Read(string cacheKey, CancellationToken cancel = default)
    {
        var (code, output, errors) = Run(null, ["lookup", "service", ServiceName, "key", cacheKey], cancel);
        return code switch
        {
            0 => output.Trim(),
            // It says nothing when there is no such token.
            1 when errors.Length == 0 => null,
            _ => throw Failed("lookup", code, errors),
        };
    }

    public void Write(string cacheKey, string registryName, string token)
    {
        var (code, _, errors) = Run(token, ["store", $"--label=Tazel registry {registryName}", "service", ServiceName, "key", cacheKey]);
        if (code != 0)
        {
            throw Failed("store", code, errors);
        }
    }

    public bool Delete(string cacheKey)
    {
        if (Read(cacheKey) is null)
        {
            return false;
        }

        var (code, _, errors) = Run(null, ["clear", "service", ServiceName, "key", cacheKey]);
        return code == 0 ? true : throw Failed("clear", code, errors);
    }

    private static KeyringUnavailableException Failed(string action, int code, string errors) =>
        new(errors.Length > 0 ? errors : $"secret-tool {action} exited with code {code}")
        {
            // D-Bus names the service when nothing on this system offers it, as on a server.
            NoneHere = errors.Contains("org.freedesktop.secrets", StringComparison.Ordinal),
        };

    private (int Code, string Output, string Errors) Run(string? input, string[] arguments, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
        {
            throw new KeyringUnavailableException("no D-Bus session bus (DBUS_SESSION_BUS_ADDRESS is not set)") { NoneHere = true };
        }

        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            // Null only for a document that a program already running opens.
            process = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new KeyringUnavailableException("secret-tool (libsecret) is not installed", error) { NoneHere = true };
        }

        using (process)
        {
            // Read beside the wait: reading to the end first would wait for as long as the program runs.
            // Both end when the program is stopped below, so the wait alone listens to the caller.
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It ended without reading; its exit code tells why.
            }

            var ended = false;
            try
            {
                ended = Task.WaitAll([process.WaitForExitAsync(CancellationToken.None), output, errors], (int)patience.TotalMilliseconds, cancel);
            }
            finally
            {
                if (!ended)
                {
                    process.Kill(entireProcessTree: true);
                }
            }

            if (!ended)
            {
                throw new KeyringUnavailableException($"the keyring did not answer within {patience.TotalSeconds:0} s");
            }

            return (process.ExitCode, output.Result, errors.Result.Trim());
        }
    }
}
