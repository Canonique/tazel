// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Canonique.Tazel.FermeDeCompilation;

/// <summary>A result as the table keeps it, without its bytes.</summary>
internal sealed record ResultRow(BlobDigest Action, long Bytes, long LastUsed, IReadOnlyList<BlobDigest> Blobs);

/// <summary>
/// The results of actions, <c>ac.sqlite3</c>: for the digest of an action, the bytes of its result and the blobs the result
/// needs. It is a cache: a database of another schema, or a file that is none, is replaced by an empty one.
/// <see cref="FermeStore"/> calls it one at a time.
/// </summary>
internal sealed class ResultTable : IDisposable
{
    // The tables as SQLite keeps their text: another text is another schema.
    private const string Results =
        "CREATE TABLE results (action TEXT PRIMARY KEY, action_size INTEGER NOT NULL, result BLOB NOT NULL, last_used INTEGER NOT NULL)";

    private const string ResultBlobs =
        "CREATE TABLE result_blobs (action TEXT NOT NULL, hash TEXT NOT NULL, size INTEGER NOT NULL, PRIMARY KEY (action, hash)) WITHOUT ROWID";

    private readonly SqliteConnection _connection;

    private ResultTable(SqliteConnection connection) => _connection = connection;

    /// <summary>Opens the table at <paramref name="path"/>.</summary>
    public static ResultTable Open(string path)
    {
        var usable = Usable(path);
        if (!usable)
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }

        var connection = Connect(path);
        try
        {
            connection.Open();
            var table = new ResultTable(connection);
            table.Execute(static command => command.CommandText = "PRAGMA journal_mode = WAL");
            if (!usable)
            {
                table.Execute(static command => command.CommandText = $"BEGIN; {Results}; {ResultBlobs}; COMMIT;");
            }

            return table;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteConnection Connect(string path) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

    // Whether there is a database of this schema at path.
    private static bool Usable(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var connection = Connect(path);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) = 2 AND total(sql IN ($results, $blobs)) = 2 FROM sqlite_schema WHERE type = 'table'";
            command.Parameters.AddWithValue("$results", Results);
            command.Parameters.AddWithValue("$blobs", ResultBlobs);
            return command.ExecuteScalar() is 1L;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    /// <summary>Every result; a row that is not one is left out.</summary>
    public IReadOnlyList<ResultRow> All()
    {
        var blobs = new Dictionary<string, List<BlobDigest>>(StringComparer.Ordinal);
        using (var command = Command(static command => command.CommandText = "SELECT action, hash, size FROM result_blobs"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (BlobDigest.TryCreate(reader.GetString(1), reader.GetInt64(2), out var blob))
                {
                    var action = reader.GetString(0);
                    if (!blobs.TryGetValue(action, out var of))
                    {
                        blobs[action] = of = [];
                    }

                    of.Add(blob);
                }
            }
        }

        var rows = new List<ResultRow>();
        using (var command = Command(static command => command.CommandText = "SELECT action, action_size, length(result), last_used FROM results"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (BlobDigest.TryCreate(reader.GetString(0), reader.GetInt64(1), out var action))
                {
                    rows.Add(new ResultRow(action, reader.GetInt64(2), reader.GetInt64(3), blobs.GetValueOrDefault(action.Hash) ?? []));
                }
            }
        }

        return rows;
    }

    /// <summary>The bytes of the result of <paramref name="action"/>.</summary>
    public byte[] Read(string action)
    {
        using var command = Command(static command => command.CommandText = "SELECT result FROM results WHERE action = $action", ("$action", action));
        return (byte[])command.ExecuteScalar()!;
    }

    /// <summary>Writes a result in place of the one its action had.</summary>
    public void Write(BlobDigest action, byte[] result, long lastUsed, IReadOnlyList<BlobDigest> blobs)
    {
        using var transaction = _connection.BeginTransaction();
        Execute(static command => command.CommandText = "DELETE FROM result_blobs WHERE action = $action", ("$action", action.Hash));
        Execute(
            static command => command.CommandText = "INSERT OR REPLACE INTO results (action, action_size, result, last_used) VALUES ($action, $size, $result, $used)",
            ("$action", action.Hash), ("$size", action.Size), ("$result", result), ("$used", lastUsed));
        foreach (var blob in blobs)
        {
            Execute(
                static command => command.CommandText = "INSERT INTO result_blobs (action, hash, size) VALUES ($action, $hash, $size)",
                ("$action", action.Hash), ("$hash", blob.Hash), ("$size", blob.Size));
        }

        transaction.Commit();
    }

    /// <summary>Keeps when the result of <paramref name="action"/> was last used.</summary>
    public void Use(string action, long lastUsed) =>
        Execute(static command => command.CommandText = "UPDATE results SET last_used = $used WHERE action = $action", ("$used", lastUsed), ("$action", action));

    /// <summary>Removes the result of <paramref name="action"/>.</summary>
    public void Delete(string action)
    {
        using var transaction = _connection.BeginTransaction();
        Execute(static command => command.CommandText = "DELETE FROM result_blobs WHERE action = $action", ("$action", action));
        Execute(static command => command.CommandText = "DELETE FROM results WHERE action = $action", ("$action", action));
        transaction.Commit();
    }

    /// <inheritdoc/>
    public void Dispose() => _connection.Dispose();

    // Microsoft.Data.Sqlite gives a command the open transaction of its connection by itself.
    private SqliteCommand Command(Action<SqliteCommand> text, params (string Name, object Value)[] parameters)
    {
        var command = _connection.CreateCommand();
        text(command);
        command.Parameters.AddRange(parameters.Select(parameter => new SqliteParameter(parameter.Name, parameter.Value)));
        return command;
    }

    private void Execute(Action<SqliteCommand> text, params (string Name, object Value)[] parameters)
    {
        using var command = Command(text, parameters);
        command.ExecuteNonQuery();
    }
}
