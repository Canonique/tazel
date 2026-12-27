// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Canonique.Tazel.CadreCeleste;

/// <summary>
/// Persists and restores <see cref="GraphSnapshot"/> metadata in SQLite so a restarted Tazel daemon can resume
/// incremental pruning without rebuilding unchanged graph state. Nodes are keyed by their kind and name, so a graph saved
/// over the one it was loaded from is written incrementally (CadreCeleste.md, "Persistence"): in one transaction, only
/// the nodes that changed, and the dependency lists only of the nodes whose dependencies changed.
/// </summary>
public static class CadreCelesteStore
{
    /// <summary>
    /// SQLite <c>user_version</c> schema version for Cadre Celeste graph persistence. 4 has the tables of 3: a graph of
    /// Tazel 0.8.1 or older may call a node current that was made from a file's old content, so it is not taken over.
    /// </summary>
    public static int SchemaVersion { get; } = 4;

    // The owner's entries in the meta table, apart from the engine's counters.
    private const string ExtraPrefix = "x:";

    /// <summary>Atomically writes <paramref name="snapshot"/> to <paramref name="path"/>, replacing what is there.</summary>
    /// <returns>The generation of the file as written, for <see cref="GenerationOf"/> and <see cref="GraphSnapshot.Generation"/>.</returns>
    public static long Save(string path, GraphSnapshot snapshot) => Save(path, snapshot, baseline: null);

    /// <summary>
    /// Writes <paramref name="snapshot"/> to <paramref name="path"/>. When <paramref name="baseline"/> is what the file
    /// holds (the snapshot it was loaded as), only the differences are written, in one transaction; otherwise the file is
    /// written whole into a temporary file and renamed into place. Either way a reader sees the old graph or the new one.
    /// A focused snapshot (<see cref="GraphSnapshot.Focus"/>) holds a part of the graph: over a baseline the file keeps the
    /// nodes that were dropped from memory, and without one only the nodes that are whole are written.
    /// </summary>
    /// <returns>The generation of the file as written.</returns>
    public static long Save(string path, GraphSnapshot snapshot, GraphSnapshot? baseline)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(snapshot);
        var fullPath = Path.GetFullPath(path);
        var generation = NewGeneration();
        if (baseline is { Generation: not 0 } && File.Exists(fullPath) && TrySaveIncrementally(fullPath, snapshot, baseline, generation))
        {
            return generation;
        }

        var dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir, $".cadre-celeste-{Guid.NewGuid():N}.sqlite3");
        try
        {
            using (var conn = Open(tempPath, SqliteOpenMode.ReadWriteCreate))
            {
                CreateSchema(conn);
                using var tx = conn.BeginTransaction();
                WriteMeta(conn, tx, snapshot, generation);
                foreach (var node in snapshot.Nodes.Where(node => !node.IsFrontier))
                {
                    UpsertNode(conn, tx, node);
                    InsertEdges(conn, tx, node);
                }

                tx.Commit();
            }

            File.Move(tempPath, fullPath, overwrite: true);
            return generation;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    /// <summary>
    /// Writes the nodes of <paramref name="changed"/> and its counters into the graph at <paramref name="path"/>, in one
    /// transaction, and leaves its other nodes as they are: <see cref="GraphEngine.SnapshotOfUnsaved"/>.
    /// </summary>
    /// <returns>The generation of the file as written, or null when it no longer is of <paramref name="generation"/> or does not open.</returns>
    public static long? Update(string path, GraphSnapshot changed, long generation)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(changed);
        try
        {
            using var conn = Open(Path.GetFullPath(path), SqliteOpenMode.ReadWrite);
            VerifySchemaVersion(conn);
            using var tx = conn.BeginTransaction();
            if (ReadGeneration(conn, tx) != generation)
            {
                return null;
            }

            var next = NewGeneration();
            WriteMeta(conn, tx, changed, next);
            foreach (var node in changed.Nodes)
            {
                UpsertNode(conn, tx, node);
                DeleteEdges(conn, tx, node.Key);
                InsertEdges(conn, tx, node);
            }

            tx.Commit();
            return next;
        }
        catch (Exception problem) when (problem is SqliteException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// The generation of the file at <paramref name="path"/>, or null when there is none that opens. It tells the owner of a
    /// graph in memory whether the file still is what it was loaded from or saved to.
    /// </summary>
    public static long? GenerationOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var conn = Open(Path.GetFullPath(path), SqliteOpenMode.ReadOnly);
            VerifySchemaVersion(conn);
            return ReadGeneration(conn);
        }
        catch (Exception problem) when (problem is SqliteException or IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Loads a persisted <see cref="GraphSnapshot"/> from <paramref name="path"/>.</summary>
    public static GraphSnapshot Load(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var conn = Open(Path.GetFullPath(path), SqliteOpenMode.ReadOnly);
        VerifySchemaVersion(conn);
        var (revision, green, red, pruned, extra) = ReadMeta(conn);
        var generation = ReadGeneration(conn);
        var edges = ReadEdges(conn);
        var nodes = ReadNodes(conn, edges);
        return new GraphSnapshot(revision, green, red, pruned, nodes) { Extra = extra, Generation = generation };
    }

    // Pooling stays off: a pooled connection keeps a file open after it was replaced.
    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        conn.Open();
        return conn;
    }

    private static bool TrySaveIncrementally(string path, GraphSnapshot snapshot, GraphSnapshot baseline, long generation)
    {
        try
        {
            using var conn = Open(path, SqliteOpenMode.ReadWrite);
            VerifySchemaVersion(conn);
            using var tx = conn.BeginTransaction();
            if (ReadGeneration(conn, tx) != baseline.Generation)
            {
                // Written by someone else since the baseline was loaded: the differences would be against another graph.
                return false;
            }

            var before = baseline.Nodes.ToDictionary(node => node.Key);
            var gone = snapshot.Focus is null ? null : StaleBehindFocus(snapshot, before);
            WriteMeta(conn, tx, snapshot, generation);
            foreach (var node in snapshot.Nodes.Where(node => !node.IsFrontier))
            {
                before.Remove(node.Key, out var old);
                if (old is not null && SameRow(old, node) && old.Dependencies.SequenceEqual(node.Dependencies))
                {
                    continue;
                }

                UpsertNode(conn, tx, node);
                if (old is null || !old.Dependencies.SequenceEqual(node.Dependencies))
                {
                    DeleteEdges(conn, tx, node.Key);
                    InsertEdges(conn, tx, node);
                }
            }

            // What the baseline had and the snapshot does not: pruned nodes, unless they only left the memory.
            foreach (var key in gone ?? [.. before.Keys])
            {
                DeleteEdges(conn, tx, key);
                Run(conn, tx, static cmd => cmd.CommandText = "DELETE FROM nodes WHERE kind = $k AND name = $n;", ("$k", key.Kind), ("$n", key.Name));
            }

            tx.Commit();
            return true;
        }
        catch (Exception problem) when (problem is SqliteException or InvalidDataException)
        {
            // Not the file the baseline came from, or not one that opens: write it whole.
            return false;
        }
    }

    // The stored nodes a focused snapshot cannot vouch for: those its nodes depend on that are not whole in it, unless
    // they were sealed exactly as they are stored. A node above them would be taken for current with another one below.
    private static List<NodeKey> StaleBehindFocus(GraphSnapshot snapshot, Dictionary<NodeKey, GraphNodeSnapshot> stored)
    {
        var held = snapshot.Nodes.ToDictionary(node => node.Key);
        return snapshot.Nodes.SelectMany(node => node.Dependencies).Distinct()
            .Where(key => stored.TryGetValue(key, out var old) &&
                (!held.TryGetValue(key, out var node) ||
                    (node.IsFrontier && (node.Hash != old.Hash || node.ChangedAt != old.ChangedAt))))
            .ToList();
    }

    private static bool SameRow(GraphNodeSnapshot a, GraphNodeSnapshot b) =>
        a.IsInput == b.IsInput && a.ChangedAt == b.ChangedAt && a.VerifiedAt == b.VerifiedAt && a.Hash == b.Hash &&
        a.ErrorMessage == b.ErrorMessage && a.Stamp == b.Stamp;

    private static void CreateSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "PRAGMA journal_mode = DELETE;\n" +
            "PRAGMA user_version = 4;\n" +
            "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);\n" +
            "CREATE TABLE nodes (kind TEXT NOT NULL, name TEXT NOT NULL, is_input INTEGER NOT NULL, changed_at INTEGER NOT NULL, " +
            "verified_at INTEGER NOT NULL, hash_hi INTEGER NOT NULL, hash_lo INTEGER NOT NULL, error_message TEXT, stamp TEXT, " +
            "PRIMARY KEY (kind, name)) WITHOUT ROWID;\n" +
            "CREATE TABLE edges (from_kind TEXT NOT NULL, from_name TEXT NOT NULL, ord INTEGER NOT NULL, to_kind TEXT NOT NULL, " +
            "to_name TEXT NOT NULL, PRIMARY KEY (from_kind, from_name, ord)) WITHOUT ROWID;";
        cmd.ExecuteNonQuery();
    }

    private static void WriteMeta(SqliteConnection conn, SqliteTransaction tx, GraphSnapshot snapshot, long generation)
    {
        Run(conn, tx, static cmd => cmd.CommandText = "DELETE FROM meta;");
        var entries = new List<(string Key, string Value)>
        {
            ("revision", snapshot.Revision.ToString(CultureInfo.InvariantCulture)),
            ("green_hits", snapshot.GreenHits.ToString(CultureInfo.InvariantCulture)),
            ("red_evaluations", snapshot.RedEvaluations.ToString(CultureInfo.InvariantCulture)),
            ("pruned_evaluations", snapshot.PrunedEvaluations.ToString(CultureInfo.InvariantCulture)),
        };
        entries.Add((GenerationKey, generation.ToString(CultureInfo.InvariantCulture)));
        entries.AddRange(snapshot.Extra.Select(entry => (ExtraPrefix + entry.Key, entry.Value)));
        foreach (var (key, value) in entries)
        {
            Run(conn, tx, static cmd => cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($k, $v);", ("$k", key), ("$v", value));
        }
    }

    private static void UpsertNode(SqliteConnection conn, SqliteTransaction tx, GraphNodeSnapshot node) =>
        Run(conn, tx,
            static cmd => cmd.CommandText =
                "INSERT OR REPLACE INTO nodes (kind, name, is_input, changed_at, verified_at, hash_hi, hash_lo, error_message, stamp) " +
                "VALUES ($k, $n, $inp, $chg, $ver, $hi, $lo, $err, $stamp);",
            ("$k", node.Key.Kind), ("$n", node.Key.Name), ("$inp", node.IsInput ? 1 : 0), ("$chg", node.ChangedAt),
            ("$ver", node.VerifiedAt), ("$hi", unchecked((long)node.Hash.High)), ("$lo", unchecked((long)node.Hash.Low)),
            ("$err", node.ErrorMessage), ("$stamp", node.Stamp));

    private static void DeleteEdges(SqliteConnection conn, SqliteTransaction tx, NodeKey key) =>
        Run(conn, tx, static cmd => cmd.CommandText = "DELETE FROM edges WHERE from_kind = $k AND from_name = $n;", ("$k", key.Kind), ("$n", key.Name));

    private static void InsertEdges(SqliteConnection conn, SqliteTransaction tx, GraphNodeSnapshot node)
    {
        if (node.Dependencies.Count == 0)
        {
            return;
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO edges (from_kind, from_name, ord, to_kind, to_name) VALUES ($fk, $fn, $ord, $tk, $tn);";
        var fromKind = cmd.Parameters.Add("$fk", SqliteType.Text);
        var fromName = cmd.Parameters.Add("$fn", SqliteType.Text);
        var ord = cmd.Parameters.Add("$ord", SqliteType.Integer);
        var toKind = cmd.Parameters.Add("$tk", SqliteType.Text);
        var toName = cmd.Parameters.Add("$tn", SqliteType.Text);
        fromKind.Value = node.Key.Kind;
        fromName.Value = node.Key.Name;
        for (var index = 0; index < node.Dependencies.Count; index++)
        {
            ord.Value = index;
            toKind.Value = node.Dependencies[index].Kind;
            toName.Value = node.Dependencies[index].Name;
            cmd.ExecuteNonQuery();
        }
    }

    // Runs one statement; the statement text is a literal at each call site, and values go in as parameters.
    private static void Run(
        SqliteConnection conn, SqliteTransaction tx, Action<SqliteCommand> statement, params (string Name, object? Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        statement(cmd);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        cmd.ExecuteNonQuery();
    }

    private const string GenerationKey = "generation";

    private static long NewGeneration() =>
        System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue) * (long)int.MaxValue +
        System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue);

    private static long ReadGeneration(SqliteConnection conn) => ReadGeneration(conn, null);

    private static long ReadGeneration(SqliteConnection conn, SqliteTransaction? tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", GenerationKey);
        return cmd.ExecuteScalar() is string text && long.TryParse(text, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static void VerifySchemaVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version != SchemaVersion)
        {
            throw new InvalidDataException($"unsupported Cadre Celeste store schema version {version} (expected {SchemaVersion})");
        }
    }

    private static (long Revision, long Green, long Red, long Pruned, Dictionary<string, string> Extra) ReadMeta(SqliteConnection conn)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            if (key.StartsWith(ExtraPrefix, StringComparison.Ordinal))
            {
                extra[key[ExtraPrefix.Length..]] = reader.GetString(1);
            }
            else
            {
                map[key] = long.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
            }
        }

        return (
            map.GetValueOrDefault("revision"),
            map.GetValueOrDefault("green_hits"),
            map.GetValueOrDefault("red_evaluations"),
            map.GetValueOrDefault("pruned_evaluations"),
            extra);
    }

    private static Dictionary<NodeKey, List<NodeKey>> ReadEdges(SqliteConnection conn)
    {
        var edges = new Dictionary<NodeKey, List<NodeKey>>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT from_kind, from_name, to_kind, to_name FROM edges ORDER BY from_kind, from_name, ord;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var from = new NodeKey(reader.GetString(0), reader.GetString(1));
            if (!edges.TryGetValue(from, out var list))
            {
                list = [];
                edges[from] = list;
            }

            list.Add(new NodeKey(reader.GetString(2), reader.GetString(3)));
        }

        return edges;
    }

    private static List<GraphNodeSnapshot> ReadNodes(SqliteConnection conn, Dictionary<NodeKey, List<NodeKey>> edges)
    {
        var nodes = new List<GraphNodeSnapshot>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT kind, name, is_input, changed_at, verified_at, hash_hi, hash_lo, error_message, stamp FROM nodes ORDER BY kind, name;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = new NodeKey(reader.GetString(0), reader.GetString(1));
            var hash = new ContentHash(unchecked((ulong)reader.GetInt64(5)), unchecked((ulong)reader.GetInt64(6)));
            var error = reader.IsDBNull(7) ? null : reader.GetString(7);
            var stamp = reader.IsDBNull(8) ? null : reader.GetString(8);
            var deps = edges.TryGetValue(key, out var list) ? (IReadOnlyList<NodeKey>)list : [];
            nodes.Add(new GraphNodeSnapshot(key, reader.GetInt32(2) != 0, reader.GetInt64(3), reader.GetInt64(4), hash, false, error, deps, stamp));
        }

        return nodes;
    }
}
