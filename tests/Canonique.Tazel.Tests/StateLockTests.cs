// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Configuration;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The OS lock on a module's .tazel/; the tests set TAZEL_HOME, so one at a time.</summary>
[Collection(nameof(TazelHomeCollection))]
public sealed class StateLockTests : IDisposable
{
    private readonly string _was = Environment.GetEnvironmentVariable(TazelHome.Variable) ?? "";
    private readonly string _home = Path.Combine(Path.GetTempPath(), "tazel-lock-home-" + Guid.NewGuid().ToString("N"));
    private readonly TemporaryModule _module = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);

    public StateLockTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable(TazelHome.Variable, _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(TazelHome.Variable, _was.Length == 0 ? null : _was);
        _module.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Fact]
    public async Task ASecondCommandSaysWhoHoldsTheLockAndWaitsForIt()
    {
        var said = new ConcurrentQueue<string>();
        var first = StateLock.Acquire(_module.Root, "build", _ => { }, TestContext.Current.CancellationToken);
        var second = Task.Run(() => StateLock.Acquire(_module.Root, "test", said.Enqueue, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

        await Task.Delay(StateLock.Poll * 5, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        var message = Assert.Single(said);
        Assert.Contains($"pid {Environment.ProcessId}, tazel build", message, StringComparison.Ordinal);
        Assert.Contains("waiting for it to finish", message, StringComparison.Ordinal);

        first.Dispose();
        using var acquired = await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Single(said);
    }

    [Fact]
    public void WaitingStopsWhenTheCommandIsCanceled()
    {
        using var first = StateLock.Acquire(_module.Root, "build", _ => { }, TestContext.Current.CancellationToken);
        using var stop = new CancellationTokenSource(StateLock.Poll * 3);
        Assert.ThrowsAny<OperationCanceledException>(() => StateLock.Acquire(_module.Root, "build", _ => { }, stop.Token));
    }

    [Fact]
    public void OtherModulesDoNotWaitAndTheLockIsFreeAgainAfterRelease()
    {
        using var other = new TemporaryModule().Write("MODULE.csx", TemporaryModule.ModuleFile);
        using (StateLock.Acquire(_module.Root, "build", _ => { }, TestContext.Current.CancellationToken))
        {
            using var elsewhere = StateLock.Acquire(other.Root, "build", _ => throw new InvalidOperationException("waited"),
                TestContext.Current.CancellationToken);
        }

        using var again = StateLock.Acquire(_module.Root, "clean", _ => throw new InvalidOperationException("waited"),
            TestContext.Current.CancellationToken);
        Assert.Single(Directory.GetFiles(Path.Combine(_home, "Locks"), "state-*.info"));
    }

    [Fact]
    public async Task CleanExpungeMovesTheCacheWhileHoldingTheLock()
    {
        Directory.CreateDirectory(Path.Combine(_module.Root, ".tazel", "out"));
        File.WriteAllText(Path.Combine(_module.Root, ".tazel", "out", "a.o"), "x");
        using var output = new StringWriter();
        var status = await Program.RunAsync(["--color", "never", "clean", "--expunge"], _module.Root, output,
            TestContext.Current.CancellationToken);
        Assert.True(status == 0, output.ToString());
        Assert.False(Directory.Exists(Path.Combine(_module.Root, ".tazel")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_home, "Locks"), "state-*.info"));
    }
}
