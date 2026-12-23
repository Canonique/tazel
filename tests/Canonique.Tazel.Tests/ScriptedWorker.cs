// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.PluginHost;

namespace Canonique.Tazel.Tests;

/// <summary>
/// A <c>tazel-plugin-host</c> in the test process: it answers the handshake and the shutdown itself and every other
/// message of Tazel with the test's script, over two pipes.
/// </summary>
internal sealed class ScriptedWorker : IPluginHostTransport
{
    private readonly Pipe _toWorker = new();
    private readonly Pipe _toTazel = new();
    private readonly Stream _fromTazel;
    private readonly Stream _answers;
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _loop;

    public ScriptedWorker(Func<ScriptedWorker, PluginHostMessage, Task> script)
    {
        Input = _toWorker.Writer.AsStream();
        Output = _toTazel.Reader.AsStream();
        _fromTazel = _toWorker.Reader.AsStream();
        _answers = _toTazel.Writer.AsStream();
        _loop = Task.Run(() => ServeAsync(script));
    }

    public Stream Input { get; }

    public Stream Output { get; }

    public Task<int> Exited => _exited.Task;

    public string Diagnostics { get; set; } = "";

    public Task SendAsync(PluginHostMessageKind kind, uint id, byte[] body) =>
        PluginHostProtocol.WriteAsync(_answers, kind, id, body, CancellationToken.None);

    /// <summary>The next message of Tazel, for a script that asks a question and waits for its answer.</summary>
    public async Task<PluginHostMessage> ReceiveAsync() =>
        await PluginHostProtocol.ReadAsync(_fromTazel, CancellationToken.None) ?? throw new EndOfStreamException();

    /// <summary>Ends the worker with <paramref name="status"/>: its output closes.</summary>
    public void Exit(int status)
    {
        _toTazel.Writer.Complete();
        _exited.TrySetResult(status);
    }

    /// <summary>Closes the output and stays: a worker that hangs after it stopped talking.</summary>
    public void CloseOutput() => _toTazel.Writer.Complete();

    public void Kill() => Exit(137);

    public async ValueTask DisposeAsync()
    {
        _toWorker.Writer.Complete();
        Exit(0);
        await _loop;
        await Input.DisposeAsync();
        await Output.DisposeAsync();
        await _fromTazel.DisposeAsync();
        await _answers.DisposeAsync();
    }

    private async Task ServeAsync(Func<ScriptedWorker, PluginHostMessage, Task> script)
    {
        try
        {
            while (await PluginHostProtocol.ReadAsync(_fromTazel, CancellationToken.None) is { } message)
            {
                switch (message.Kind)
                {
                    case PluginHostMessageKind.Hello:
                        var hello = PluginHostProtocol.DecodeHello(message.Body);
                        await SendAsync(PluginHostMessageKind.Welcome, 0, PluginHostProtocol.Encode(
                            new WelcomeMessage(hello.MaxProtocol, hello.PluginApi, hello.Schema, "scripted")));
                        break;
                    case PluginHostMessageKind.Shutdown:
                        Exit(0);
                        return;
                    default:
                        await script(this, message);
                        break;
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A script that fails ends the worker with why, so the request of the test fails instead of waiting.
            Diagnostics = error.ToString();
            Exit(70);
        }
    }
}
