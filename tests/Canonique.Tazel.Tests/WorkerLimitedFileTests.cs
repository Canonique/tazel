// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Reapi;
using Canonique.Tazel.Worker;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The file that takes what a command of a worker prints.</summary>
public sealed class WorkerLimitedFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tazel-worker-printed-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Printed => Path.Combine(_root, "printed");

    private string Read()
    {
        using var reader = new StreamReader(new FileStream(Printed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task EveryWayOfWritingCountsTowardsTheLimit()
    {
        await using var file = new LimitedFile(Printed, 8);
        Assert.Equal(Printed, file.Path);
        var bytes = Encoding.ASCII.GetBytes("abcdefgh");
        file.Write(bytes, 0, 2);
#pragma warning disable CA1835 // The overload that takes an array is what is checked.
        await file.WriteAsync(bytes, 2, 2, Cancel);
#pragma warning restore CA1835
        file.Write(bytes.AsSpan(4, 2));
        await file.WriteAsync(bytes.AsMemory(6, 2), Cancel);
        Assert.Equal((8L, 8L), (file.Length, file.Position));
        await file.FlushAsync(Cancel);
        Assert.Equal("abcdefgh", Read());

        // One byte more is too much, however it comes, and none of it is written.
        foreach (var write in new Func<Task>[]
                 {
                     () => Task.Run(() => file.Write(bytes, 0, 1), Cancel),
#pragma warning disable CA1835
                     () => file.WriteAsync(bytes, 0, 1, Cancel),
#pragma warning restore CA1835
                     () => file.WriteAsync(bytes.AsMemory(0, 1), Cancel).AsTask(),
                 })
        {
            var error = await Assert.ThrowsAsync<ActionException>(write);
            Assert.Equal(GrpcStatusCode.FailedPrecondition, error.Code);
            Assert.Equal("the command printed more than 8 bytes", error.Message);
        }

        Assert.Equal(8, file.Length);
    }

    [Fact]
    public void ItCanOnlyBeWritten()
    {
        using var file = new LimitedFile(Printed, 8);
        Assert.Equal((false, false, true), (file.CanRead, file.CanSeek, file.CanWrite));
        file.Write([(byte)'a'], 0, 1);
        file.Flush();
        Assert.Equal("a", Read());
        Assert.Throws<NotSupportedException>(() => file.ReadExactly(new byte[1], 0, 1));
        Assert.Throws<NotSupportedException>(() => file.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => file.SetLength(0));
        Assert.Throws<NotSupportedException>(() => file.Position = 0);
        Assert.Equal((1L, 1L), (file.Length, file.Position));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingItGivesTheFileUp(bool awaited)
    {
        var file = new LimitedFile(Printed, 8);
        file.Write([(byte)'a']);
        if (awaited)
        {
            await file.DisposeAsync();
        }
        else
        {
            file.Dispose();
        }

        Assert.Throws<ObjectDisposedException>(() => file.Write([(byte)'b']));
        // Nothing holds it any more.
        using var alone = new FileStream(Printed, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal('a', alone.ReadByte());
        Assert.Equal(1, alone.Length);
    }
}
