// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Threading;

namespace Progmasoft.Tazel.PluginHost;

/// <summary>
/// The entry of <c>tazel-plugin-host</c>. Its standard input and output carry the protocol and nothing else: what a
/// plugin writes to <see cref="Console.Out"/> goes to standard error, which Tazel reads as diagnostics. It ends when
/// Tazel asks it to, or when its standard input closes because Tazel went away.
/// </summary>
internal static class Program
{
    /// <summary>The exit status of a worker whose peer broke the protocol.</summary>
    public const int ProtocolError = 2;

    /// <summary>The exit status of a worker that refused the handshake.</summary>
    public const int Refused = 3;

    public static int Main(string[] args)
    {
        if (args.Length != 0)
        {
            Console.Error.WriteLine("tazel-plugin-host takes no arguments; Tazel starts it and talks to it over its standard input and output");
            return Refused;
        }

        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        using var server = new PluginHostServer(input, output, Console.Error);
        return server.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
    }
}
