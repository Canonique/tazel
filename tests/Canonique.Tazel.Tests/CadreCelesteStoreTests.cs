// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Canonique.Tazel.CadreCeleste;
using Canonique.Tazel.Project;
using Xunit;

namespace Canonique.Tazel.Tests;

/// <summary>The store of the Cadre Celeste graph: whole and incremental saves.</summary>
public sealed class CadreCelesteStoreTests
{
    private static GraphNodeSnapshot Node(string name, long verified, params string[] dependencies) =>
        new(new NodeKey("action", name), false, 1, verified, ContentHash.FromString(name), false, null,
            [.. dependencies.Select(dependency => new NodeKey("file", dependency))]);

    private static GraphNodeSnapshot File(string name, string? stamp) =>
        new(new NodeKey("file", name), true, 1, 1, ContentHash.FromString(name), false, null, [], stamp);

    private static GraphSnapshot Graph(long revision, IEnumerable<GraphNodeSnapshot> nodes, string commands) =>
        new(revision, 0, 0, 0, [.. nodes]) { Extra = new Dictionary<string, string>(StringComparer.Ordinal) { ["commands"] = commands } };

    // What a node is, apart from its value, in a form two snapshots compare by.
    private static List<string> Shape(GraphSnapshot snapshot) =>
        [.. snapshot.Nodes
            .Select(node => $"{node.Key} {node.IsInput} {node.ChangedAt} {node.VerifiedAt} {node.Hash} {node.ErrorMessage} {node.Stamp} " +
                string.Join(",", node.Dependencies))
            .Order(StringComparer.Ordinal)];

    private static string? Identity(string path) =>
        OperatingSystem.IsLinux() || OperatingSystem.IsWindows() ? FileStamps.Of(path)!.Value.Stamp.Split(':')[^1] : null;

    [Fact]
    public void AnIncrementalSaveEndsAsAWholeOneWould()
    {
        using var module = new TemporaryModule();
        var path = Path.Combine(module.Root, "graph.sqlite3");
        CadreCelesteStore.Save(path, Graph(5, [Node("a", 5, "x", "y"), Node("b", 5, "y"), Node("gone", 5, "z"),
            File("x", "1"), File("y", "2"), File("z", "3")], "5:100"));
        var baseline = CadreCelesteStore.Load(path);
        Assert.NotEqual(0, baseline.Generation);
        var identity = Identity(path);

        // a verified again, b with other dependencies, gone pruned with its file, c new, y with a new stamp.
        var next = Graph(9, [Node("a", 9, "x", "y"), Node("b", 9, "x"), Node("c", 9, "y"),
            File("x", "1"), File("y", "7")], "5:100;9:200");
        CadreCelesteStore.Save(path, next, baseline);

        var loaded = CadreCelesteStore.Load(path);
        Assert.Equal(Shape(next), Shape(loaded));
        Assert.Equal(9, loaded.Revision);
        Assert.Equal("5:100;9:200", loaded.Extra["commands"]);
        Assert.NotEqual(baseline.Generation, loaded.Generation);
        // Written in place, not replaced.
        Assert.Equal(identity, Identity(path));
    }

    [Fact]
    public void ABaselineFromAnOlderGenerationWritesTheWholeGraph()
    {
        using var module = new TemporaryModule();
        var path = Path.Combine(module.Root, "graph.sqlite3");
        CadreCelesteStore.Save(path, Graph(1, [Node("a", 1, "x"), File("x", "1")], ""));
        var stale = CadreCelesteStore.Load(path);
        // Someone else saved since: the file holds another graph than the baseline.
        CadreCelesteStore.Save(path, Graph(2, [Node("other", 2, "q"), File("q", "1")], ""));

        var next = Graph(3, [Node("a", 3, "x"), File("x", "1")], "");
        CadreCelesteStore.Save(path, next, stale);

        Assert.Equal(Shape(next), Shape(CadreCelesteStore.Load(path)));
    }

    [Fact]
    public void AGraphOfAnotherSchemaDoesNotLoad()
    {
        using var module = new TemporaryModule();
        var path = Path.Combine(module.Root, "graph.sqlite3");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE nodes (id INTEGER); PRAGMA user_version = 2;";
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => CadreCelesteStore.Load(path));
        // A save over it with no baseline replaces it.
        CadreCelesteStore.Save(path, Graph(1, [File("x", "1")], ""));
        Assert.Single(CadreCelesteStore.Load(path).Nodes);
    }

    [Fact]
    public void AnUnchangedGraphSavesWithoutTouchingANode()
    {
        using var module = new TemporaryModule();
        var path = Path.Combine(module.Root, "graph.sqlite3");
        var graph = Graph(4, [Node("a", 4, "x"), File("x", "1")], "4:1");
        CadreCelesteStore.Save(path, graph);
        var baseline = CadreCelesteStore.Load(path);

        CadreCelesteStore.Save(path, graph, baseline);

        Assert.Equal(Shape(graph), Shape(CadreCelesteStore.Load(path)));
    }
}
