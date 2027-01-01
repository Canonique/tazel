// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Canonique.Tazel.PluginHost;

/// <summary>
/// What the worker may ask of Tazel while a request runs. Each answer is Tazel's to give: by default every question is
/// refused, so a request can ask only what its observer allows (fail closed).
/// </summary>
internal class PluginHostObserver
{
    /// <summary>Refuses everything.</summary>
    public static PluginHostObserver None { get; } = new();

    /// <summary>A status line of a plugin being applied.</summary>
    public virtual void Status(string text)
    {
    }

    /// <summary>A line a step logged.</summary>
    public virtual void Log(string text)
    {
    }

    /// <summary>A step asks Tazel to run a program.</summary>
    public virtual Task<ProgramReply> RunProgramAsync(ProgramRequest request, CancellationToken cancel) =>
        Task.FromResult(new ProgramReply(-1, "", "this request may not run programs"));

    /// <summary>A step asks where a program is.</summary>
    public virtual Task<FindProgramReply> FindProgramAsync(FindProgramRequest request, CancellationToken cancel) =>
        Task.FromResult(new FindProgramReply(null));

    /// <summary>A project file asks for a value of tazel_envs.txt.</summary>
    public virtual Task<EnvironmentValueReply> EnvironmentValueAsync(EnvironmentValueRequest request, CancellationToken cancel) =>
        Task.FromResult(new EnvironmentValueReply(null, null));
}

/// <summary>
/// Tazel's side of one connection to <c>tazel-plugin-host</c>: the handshake, then requests that may run at once, each
/// answered by its id. Every message of the worker is checked before it is acted on: its id must be a request of
/// Tazel that is running, its kind one that request may receive, a question must name a request that may ask it, and
/// every payload must decode exactly. A message that breaks any of this, or the end of the worker, ends the connection:
/// the worker is stopped and every running request fails, so nothing a broken worker said is taken.
/// </summary>
internal sealed class PluginHostConnection : IAsyncDisposable
{
    /// <summary>How long the handshake may take.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long a canceled request is given to end before the worker is stopped.</summary>
    public static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(10);

    private readonly IPluginHostTransport _transport;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<uint, Pending> _pending = new();
    private readonly CancellationTokenSource _closed = new();
    private Task _reader = Task.CompletedTask;
    private int _nextId;
    private string? _broken;

    private PluginHostConnection(IPluginHostTransport transport) => _transport = transport;

    /// <summary>The worker's answer to the handshake.</summary>
    public WelcomeMessage Welcome { get; private set; } = new(0, "", "", "");

    /// <summary>Why the connection ended, or null while it serves.</summary>
    public string? Broken => Volatile.Read(ref _broken);

    /// <summary>Completes when the connection ends.</summary>
    public Task Completion => _reader;

    /// <summary>Opens a connection over <paramref name="transport"/>: Tazel's protocols and API, and the worker's choice.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Returned to caller on success; disposed asynchronously in finally on failure.")]
    public static async Task<PluginHostConnection> OpenAsync(IPluginHostTransport transport, string pluginApi, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(transport);
        var connection = new PluginHostConnection(transport);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(HandshakeTimeout);
        try
        {
            await PluginHostProtocol.WriteAsync(transport.Input, PluginHostMessageKind.Hello, 0,
                PluginHostProtocol.Encode(new HelloMessage(PluginHostProtocol.MinProtocol, PluginHostProtocol.MaxProtocol, pluginApi,
                    DslValueCodec.Schema)), limit.Token).ConfigureAwait(false);
            var answer = await PluginHostProtocol.ReadAsync(transport.Output, limit.Token).ConfigureAwait(false);
            switch (answer)
            {
                case { Kind: PluginHostMessageKind.Welcome, Id: 0 } welcome:
                    var message = PluginHostProtocol.DecodeWelcome(welcome.Body);
                    if (message.Protocol < PluginHostProtocol.MinProtocol || message.Protocol > PluginHostProtocol.MaxProtocol ||
                        message.PluginApi != pluginApi || message.Schema != DslValueCodec.Schema)
                    {
                        throw new PluginHostException(
                            $"tazel-plugin-host chose protocol {message.Protocol} with plugin API {message.PluginApi}, which this Tazel does not speak");
                    }

                    connection.Welcome = message;
                    break;
                case { Kind: PluginHostMessageKind.Failed, Id: 0 } failed:
                    throw new PluginHostException($"tazel-plugin-host refused Tazel: {PluginHostProtocol.DecodeFailed(failed.Body).Message}");
                case null:
                    throw new PluginHostException($"tazel-plugin-host ended before it answered{Tail(transport)}");
                default:
                    throw new PluginHostException($"tazel-plugin-host answered the handshake with {answer.Value.Kind}");
            }

            connection._reader = Task.Run(connection.ReadLoopAsync, CancellationToken.None);
            var opened = connection;
            connection = null;
            return opened;
        }
        catch (OperationCanceledException error) when (!cancel.IsCancellationRequested)
        {
            transport.Kill();
            throw new PluginHostException($"tazel-plugin-host did not answer within {HandshakeTimeout.TotalSeconds} seconds{Tail(transport)}", error);
        }
        catch (Exception error) when (error is PluginHostProtocolException or IOException)
        {
            transport.Kill();
            throw new PluginHostException($"tazel-plugin-host broke the handshake: {error.Message}{Tail(transport)}", error);
        }
        catch
        {
            transport.Kill();
            throw;
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Sends a request and waits for its answer: a message of <paramref name="answer"/>, or a failure, which becomes a
    /// <see cref="PluginHostFailure"/>. Meanwhile <paramref name="observer"/> answers what the worker asks. When
    /// <paramref name="cancel"/> fires the worker is asked to stop the request, and stopped itself after a grace;
    /// <paramref name="timeout"/> stops the worker when it passes.
    /// </summary>
    public async Task<byte[]> RequestAsync(
        PluginHostMessageKind kind, byte[] body, PluginHostMessageKind answer, PluginHostObserver observer, TimeSpan? timeout,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(observer);
        if (Broken is { } broken)
        {
            throw new PluginHostException(broken);
        }

        var id = (uint)Interlocked.Increment(ref _nextId) & ~PluginHostProtocol.WorkerRequest;
        var pending = new Pending(kind, answer, observer);
        _pending[id] = pending;
        try
        {
            await SendAsync(kind, id, body).ConfigureAwait(false);
            using var stopping = cancel.Register(() => _ = CancelAsync(id));
            var seconds = timeout?.TotalSeconds ?? 0;
            using var limit = timeout is { } span ? new CancellationTokenSource(span) : null;
            using var expired = limit?.Token.Register(() => Break($"tazel-plugin-host did not answer {kind} within {seconds} seconds"));
            var reply = await pending.Reply.Task.ConfigureAwait(false);
            if (reply.Kind == PluginHostMessageKind.Failed)
            {
                var failure = PluginHostProtocol.DecodeFailed(reply.Body);
                if (failure.Kind == FailureKind.Canceled || cancel.IsCancellationRequested)
                {
                    throw new OperationCanceledException(failure.Message, cancel);
                }

                throw new PluginHostFailure(failure.Kind, failure.Message) { MissingSettings = failure.MissingSettings ?? [] };
            }

            return reply.Body;
        }
        catch (PluginHostException) when (cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancel);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Asks the worker to end, then waits for it; a worker that does not end is stopped.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Broken is null)
        {
            try
            {
                await SendAsync(PluginHostMessageKind.Shutdown, 0, []).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or PluginHostException)
            {
                // Gone already.
            }
        }

        if (await Task.WhenAny(_transport.Exited, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false) != _transport.Exited)
        {
            _transport.Kill();
        }

        Break("the connection to tazel-plugin-host was closed");
        await _reader.ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
        _closed.Dispose();
        _write.Dispose();
    }

    /// <summary>Ends the connection: the worker is stopped and every running request fails with <paramref name="why"/>.</summary>
    public void Break(string why)
    {
        if (Interlocked.CompareExchange(ref _broken, why, null) is not null)
        {
            return;
        }

        _transport.Kill();
        try
        {
            _closed.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Closed already.
        }

        foreach (var pending in _pending.Values)
        {
            pending.Reply.TrySetException(new PluginHostException(why));
        }
    }

    private async Task CancelAsync(uint id)
    {
        try
        {
            await SendAsync(PluginHostMessageKind.Cancel, id, []).ConfigureAwait(false);
            await Task.Delay(CancelGrace, _closed.Token).ConfigureAwait(false);
            if (_pending.ContainsKey(id))
            {
                Break("tazel-plugin-host did not stop a canceled request");
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or PluginHostException)
        {
            // The connection ended meanwhile.
        }
    }

    private async Task SendAsync(PluginHostMessageKind kind, uint id, byte[] body)
    {
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Broken is { } broken && kind != PluginHostMessageKind.Shutdown)
            {
                throw new PluginHostException(broken);
            }

            await PluginHostProtocol.WriteAsync(_transport.Input, kind, id, body, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var message = await PluginHostProtocol.ReadAsync(_transport.Output, _closed.Token).ConfigureAwait(false);
                if (message is null)
                {
                    var status = await _transport.Exited.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Break($"tazel-plugin-host ended with {status}{Tail(_transport)}");
                    return;
                }

                Handle(message.Value);
            }
        }
        catch (OperationCanceledException)
        {
            // The connection was closed.
        }
        catch (TimeoutException)
        {
            Break($"tazel-plugin-host closed its output and did not end{Tail(_transport)}");
        }
        catch (Exception error) when (error is PluginHostProtocolException or IOException or ObjectDisposedException)
        {
            Break($"tazel-plugin-host broke the protocol: {error.Message}{Tail(_transport)}");
        }
    }

    private void Handle(PluginHostMessage message)
    {
        if ((message.Id & PluginHostProtocol.WorkerRequest) != 0)
        {
            Question(message);
            return;
        }

        if (!_pending.TryGetValue(message.Id, out var pending))
        {
            throw new PluginHostProtocolException($"the worker sent {message.Kind} for {message.Id}, which is not a running request");
        }

        switch (message.Kind)
        {
            case PluginHostMessageKind.Status when pending.Kind == PluginHostMessageKind.ApplyPlugin:
                pending.Observer.Status(PluginHostProtocol.DecodeText(message.Body));
                return;
            case PluginHostMessageKind.Log when pending.Kind == PluginHostMessageKind.RunStep:
                pending.Observer.Log(PluginHostProtocol.DecodeText(message.Body));
                return;
            case PluginHostMessageKind.Failed:
                _ = PluginHostProtocol.DecodeFailed(message.Body);
                pending.Reply.TrySetResult(message);
                return;
            default:
                if (message.Kind != pending.Answer)
                {
                    throw new PluginHostProtocolException($"the worker answered {pending.Kind} with {message.Kind}");
                }

                pending.Reply.TrySetResult(message);
                return;
        }
    }

    /// <summary>A question of the worker: it must name a running request that may ask it; the observer answers.</summary>
    private void Question(PluginHostMessage message)
    {
        switch (message.Kind)
        {
            case PluginHostMessageKind.RunProgram:
                var program = PluginHostProtocol.DecodeProgramRequest(message.Body);
                var step = Asking(program.StepId, PluginHostMessageKind.RunStep, message.Kind);
                Answer(message.Id, PluginHostMessageKind.ProgramResult, async cancel =>
                    PluginHostProtocol.Encode(await step.Observer.RunProgramAsync(program, cancel).ConfigureAwait(false)));
                return;
            case PluginHostMessageKind.FindProgram:
                var find = PluginHostProtocol.DecodeFindProgramRequest(message.Body);
                var finder = Asking(find.StepId, PluginHostMessageKind.RunStep, message.Kind);
                Answer(message.Id, PluginHostMessageKind.FindProgramResult, async cancel =>
                    PluginHostProtocol.Encode(await finder.Observer.FindProgramAsync(find, cancel).ConfigureAwait(false)));
                return;
            case PluginHostMessageKind.GetEnvironmentValue:
                var value = PluginHostProtocol.DecodeEnvironmentValueRequest(message.Body);
                var evaluation = Asking(value.EvaluateId, PluginHostMessageKind.Evaluate, message.Kind);
                Answer(message.Id, PluginHostMessageKind.EnvironmentValueResult, async cancel =>
                    PluginHostProtocol.Encode(await evaluation.Observer.EnvironmentValueAsync(value, cancel).ConfigureAwait(false)));
                return;
            default:
                throw new PluginHostProtocolException($"the worker sent {message.Kind} as a question");
        }
    }

    private Pending Asking(uint id, PluginHostMessageKind kind, PluginHostMessageKind question) =>
        (id & PluginHostProtocol.WorkerRequest) == 0 && _pending.TryGetValue(id, out var pending) && pending.Kind == kind
            ? pending
            : throw new PluginHostProtocolException($"the worker asked {question} for {id}, which is not a running {kind}");

    private void Answer(uint id, PluginHostMessageKind kind, Func<CancellationToken, Task<byte[]>> work) =>
        _ = Task.Run(async () =>
        {
            try
            {
                var body = await work(_closed.Token).ConfigureAwait(false);
                await SendAsync(kind, id, body).ConfigureAwait(false);
            }
            catch (PluginHostProtocolException error)
            {
                Break($"tazel-plugin-host answer broke the protocol: {error.Message}{Tail(_transport)}");
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or PluginHostException)
            {
                // The connection ended meanwhile.
            }
        });

    private static string Tail(IPluginHostTransport transport) =>
        transport.Diagnostics is { Length: > 0 } text ? $"; it wrote:\n  {text.Replace("\n", "\n  ", StringComparison.Ordinal)}" : "";

    private sealed class Pending(PluginHostMessageKind kind, PluginHostMessageKind answer, PluginHostObserver observer)
    {
        public PluginHostMessageKind Kind { get; } = kind;

        public PluginHostMessageKind Answer { get; } = answer;

        public PluginHostObserver Observer { get; } = observer;

        public TaskCompletionSource<PluginHostMessage> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>A request the worker answered with a failure: the plugin or project file reported it, threw, or was refused.</summary>
internal sealed class PluginHostFailure : Exception
{
    /// <summary>A failure of a kind.</summary>
    public PluginHostFailure(FailureKind kind, string message)
        : base(message) => Kind = kind;

    /// <summary>The labels of the build settings that the project file read and nobody has declared.</summary>
    public IReadOnlyCollection<string> MissingSettings { get; init; } = [];

    /// <summary>Nothing to say.</summary>
    public PluginHostFailure()
    {
    }

    /// <summary>What went wrong, and why.</summary>
    public PluginHostFailure(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>Nothing to say.</summary>
    public PluginHostFailure(string message)
        : base(message)
    {
    }

    /// <summary>Why it failed.</summary>
    public FailureKind Kind { get; }
}
