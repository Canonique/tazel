// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Progmasoft.Tazel.Cli;
using Progmasoft.Tazel.Driver;
using Xunit;

namespace Progmasoft.Tazel.Tests;

/// <summary>The index of action records, <c>.tazel/state.sqlite3</c> (Next.md §14.1.1).</summary>
public sealed class ActionStoreTests
{
    private static BuildAction Action(string root, string output, ActionKind kind = ActionKind.Compile, string? target = "//:app",
        string command = "cc") => new()
        {
            Kind = kind,
            Target = target,
            Description = "x",
            Command = [command],
            Directory = root,
            Inputs = [],
            Outputs = [output],
        };

    [Fact]
    public void AnIdSeparatesConfigurationsKindsAndTargetsAndIgnoresTheCommand()
    {
        using var module = new TemporaryModule();
        var debug = ActionStore.IdOf(Action(module.Root, ".tazel/out/linux-amd64-debug/main.c.o"));
        Assert.Equal(64, debug.Length);
        Assert.Equal(debug, ActionStore.IdOf(Action(module.Root, ".tazel/out/linux-amd64-debug/main.c.o", command: "clang")));
        Assert.Equal(debug, ActionStore.IdOf(Action(module.Root, Path.Combine(module.Root, ".tazel/out/linux-amd64-debug/main.c.o"))));
        var others = new HashSet<string>
        {
            ActionStore.IdOf(Action(module.Root, ".tazel/out/linux-amd64-release/main.c.o")),
            ActionStore.IdOf(Action(module.Root, ".tazel/out/linux-amd64-debug/main.c.o", ActionKind.CompileAndLink)),
            ActionStore.IdOf(Action(module.Root, ".tazel/out/linux-amd64-debug/main.c.o", target: "//:other")),
            ActionStore.IdOf(Action(module.Root, ".tazel/out/linux-amd64-debug/main.c.o", target: null)),
        };
        Assert.Equal(4, others.Count);
        Assert.DoesNotContain(debug, others);
    }

    [Fact]
    public void ARecordIsWrittenReadReplacedAndDeleted()
    {
        using var module = new TemporaryModule();
        using var store = ActionStore.Open(Path.Combine(module.Root, ".tazel"));
        Assert.Null(store.Read("one"));
        var digest = new string('b', 64);
        store.Write(new ActionRecord("one", "/o", new string('a', 64), ActionKind.Link, null,
            [new RecordedFile("/i", digest, RecordedRole.Input), new RecordedFile("/o", digest, RecordedRole.Output)]));
        var read = store.Read("one")!;
        Assert.Equal(ActionKind.Link, read.Kind);
        Assert.Null(read.Target);
        Assert.Equal([new RecordedFile("/i", digest, RecordedRole.Input), new RecordedFile("/o", digest, RecordedRole.Output)], read.Files);

        store.Write(read with { Files = [new RecordedFile("/o", digest, RecordedRole.Output)] });
        Assert.Single(store.Read("one")!.Files);
        Assert.Single(store.All());
        store.Delete("one");
        Assert.Null(store.Read("one"));
        Assert.Empty(store.All());
    }

    [Fact]
    public void AStoreThatIsNeverUsedWritesNothing()
    {
        using var module = new TemporaryModule();
        var store = ActionStore.Open(Path.Combine(module.Root, ".tazel"));
        store.Dispose();

        Assert.False(Directory.Exists(Path.Combine(module.Root, ".tazel")));
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("schema 1")]
    [InlineData("garbage")]
    public void AnIndexOfAnotherSchemaOrNoDatabaseIsReplacedAndSaidSo(string kind)
    {
        using var module = new TemporaryModule();
        var state = Path.Combine(module.Root, ".tazel");
        var path = Path.Combine(state, ActionStore.FileName);
        Directory.CreateDirectory(state);
        if (kind.StartsWith("schema", StringComparison.Ordinal))
        {
            // Schema 1 is the index of Tazel before test results moved into it.
            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            if (kind == "schema 1")
            {
                command.CommandText = "CREATE TABLE t (x); PRAGMA user_version = 1;";
            }
            else
            {
                command.CommandText = "CREATE TABLE t (x); PRAGMA user_version = 7;";
            }
            command.ExecuteNonQuery();
        }
        else
        {
            File.WriteAllText(path, "this is not a database, and it is long enough to have a header of its own...");
        }

        Assert.NotNull(ActionStore.Problem(path));
        var census = new CacheChecks(module.Root).Actions();
        var broken = Assert.Single(census.Broken);
        Assert.Equal(path, broken.File);

        var said = new List<string>();
        using (var store = ActionStore.Open(state, said.Add))
        {
            Assert.Null(store.Read("any"));
        }

        Assert.Contains("every action runs once", Assert.Single(said), StringComparison.Ordinal);
        Assert.Null(ActionStore.Problem(path));
        Assert.Empty(new CacheChecks(module.Root).Actions().Broken);
    }

    [Fact]
    public void ATestKeepsItsPassAndItsFailureApartAndGoesWhenItHoldsNeither()
    {
        using var module = new TemporaryModule();
        var state = Path.Combine(module.Root, ".tazel");
        var key = new string('a', 64);
        using var store = ActionStore.Open(state);
        Assert.Null(store.ReadTest("c", "//:t"));

        store.WritePass("c", "//:t", key);
        Assert.Equal(new TestRecord("c", "//:t", key, false), store.ReadTest("c", "//:t"));
        store.WriteFailed("c", "//:t", true);
        Assert.Equal(new TestRecord("c", "//:t", key, true), store.ReadTest("c", "//:t"));
        store.WritePass("c", "//:t", null);
        Assert.Equal(new TestRecord("c", "//:t", null, true), store.ReadTest("c", "//:t"));
        Assert.Null(store.ReadTest("other", "//:t"));

        store.WriteFailed("d", "//:u", true);
        Assert.Equal(["//:t", "//:u"], store.AllTests().Select(test => test.Label));

        // Neither a pass nor a failure: nothing is left of it.
        store.WriteFailed("c", "//:t", false);
        Assert.Null(store.ReadTest("c", "//:t"));
        store.WriteFailed("e", "//:never", false);
        Assert.Null(store.ReadTest("e", "//:never"));
        Assert.Single(store.AllTests());
    }

    [Fact]
    public void RepairRemovesAnIndexThatDoesNotOpen()
    {
        using var module = new TemporaryModule();
        var path = Path.Combine(module.Root, ".tazel", ActionStore.FileName);
        module.Write($".tazel/{ActionStore.FileName}", "not a database at all, but long enough to be read as a header....");
        var broken = Assert.Single(new CacheChecks(module.Root).Actions().Broken);
        broken.Remove!();
        Assert.False(File.Exists(path));
    }
}
