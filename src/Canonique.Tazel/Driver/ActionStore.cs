// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Canonique.Tazel.Driver;

/// <summary>Why a file is in the record of an action.</summary>
internal enum RecordedRole
{
    /// <summary>A declared input.</summary>
    Input,

    /// <summary>An input the command found by itself, from its depfile.</summary>
    Discovered,

    /// <summary>An output the action wrote.</summary>
    Output,

    /// <summary>A program of this machine that made the outputs; its digest is <see cref="Tools.IdentityOf"/>.</summary>
    Tool,
}

/// <summary>A file of an action's record: its full path, its SHA-256 and why it is there.</summary>
internal readonly record struct RecordedFile(string Path, string Digest, RecordedRole Role);

/// <summary>What an action read and wrote the last time it ran and succeeded.</summary>
/// <param name="Id">The ActionId: stable across content changes, distinct across configurations.</param>
/// <param name="Output">The full path of the action's first output.</param>
/// <param name="Key">The digest of its command, directory and environment.</param>
/// <param name="Kind">What the action does.</param>
/// <param name="Target">The label of its target; null for none.</param>
/// <param name="Files">Every input, discovered input and output, with its digest.</param>
internal sealed record ActionRecord(
    string Id, string Output, string Key, ActionKind Kind, string? Target, IReadOnlyList<RecordedFile> Files)
{
    /// <summary>The files by their paths.</summary>
    public Dictionary<string, RecordedFile> ByPath()
    {
        var files = new Dictionary<string, RecordedFile>(StringComparer.Ordinal);
        foreach (var file in Files)
        {
            files[file.Path] = file;
        }

        return files;
    }
}

/// <summary>What is known of a test in one configuration.</summary>
/// <param name="Configuration">The configuration, <c>&lt;platform&gt;-&lt;mode&gt;[-coverage]/&lt;fingerprint&gt;</c>.</param>
/// <param name="Label">The canonical label of the test.</param>
/// <param name="Passed">The key of its last run when that run passed and may stand for the next; null for none.</param>
/// <param name="Failed">Whether its last run failed.</param>
internal sealed record TestRecord(string Configuration, string Label, string? Passed, bool Failed);

/// <summary>
/// The index of action records and test results of a module, <c>.tazel/state.sqlite3</c>. It is a cache: a database of another schema,
/// or one that is not a database, is replaced by an empty one, and every action runs once. The connection opens on first
/// use, so a build that reads and writes no record (<c>--nocache</c>) does not touch the file. One connection serves
/// the whole process, one statement at a time; builds of one module in different processes are kept apart by the state
/// lock, not by SQLite.
/// </summary>
internal sealed class ActionStore : IDisposable
{
    /// <summary>The schema this Tazel reads and writes, as <c>PRAGMA user_version</c>.</summary>
    public const int Schema = 2;

    /// <summary>The name of the database in the state directory.</summary>
    public const string FileName = "state.sqlite3";

    private readonly System.Threading.Lock _gate = new();
    private readonly Action<string>? _said;
    private SqliteConnection? _connection;

    private ActionStore(string path, Action<string>? said)
    {
        Path = path;
        _said = said;
    }

    /// <summary>The full path of the database.</summary>
    public string Path { get; }

    /// <summary>
    /// The store of the state directory <paramref name="stateDirectory"/>, opened when first used; <paramref name="said"/>
    /// hears when an unreadable database or one of another schema is replaced.
    /// </summary>
    public static ActionStore Open(string stateDirectory, Action<string>? said = null)
    {
        ArgumentNullException.ThrowIfNull(stateDirectory);
        return new ActionStore(System.IO.Path.Combine(System.IO.Path.GetFullPath(stateDirectory), FileName), said);
    }

    /// <summary>
    /// The ActionId of <paramref name="action"/> (Next.md §14.1.1): the SHA-256 of the length-prefixed label of its
    /// target, its kind and the path of its first output relative to the directory it runs in. That path names the
    /// platform, mode and package, so actions of different configurations have different ids.
    /// </summary>
    public static string IdOf(BuildAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Id;
    }

    /// <summary>
    /// The ActionId of an action of <paramref name="target"/> and <paramref name="kind"/> whose logical output is
    /// <paramref name="output"/>, relative to the main module root with <c>/</c>.
    /// </summary>
    public static string IdOf(string? target, ActionKind kind, string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var text = new StringBuilder();
        foreach (var field in new[] { target ?? "", kind.ToString(), output.Replace('\\', '/') })
        {
            text.Append(Encoding.UTF8.GetByteCount(field)).Append(':').Append(field);
        }

        return Digests.Sha256(Encoding.UTF8.GetBytes(text.ToString()));
    }

    /// <summary>The record of the action <paramref name="id"/>, or null when there is none.</summary>
    public ActionRecord? Read(string id)
    {
        lock (_gate)
        {
            var connection = Connection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT output, key, kind, target FROM actions WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            var (output, key, kind) = (reader.GetString(0), reader.GetString(1), (ActionKind)reader.GetInt32(2));
            var target = reader.IsDBNull(3) ? null : reader.GetString(3);
            return new ActionRecord(id, output, key, kind, target, FilesOf(connection, id));
        }
    }

    /// <summary>Every record, ordered by the path of its first output.</summary>
    public IReadOnlyList<ActionRecord> All()
    {
        lock (_gate)
        {
            var connection = Connection();
            var heads = new List<(string Id, string Output, string Key, ActionKind Kind, string? Target)>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT id, output, key, kind, target FROM actions ORDER BY output, id";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    heads.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), (ActionKind)reader.GetInt32(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4)));
                }
            }

            return heads.ConvertAll(head =>
                new ActionRecord(head.Id, head.Output, head.Key, head.Kind, head.Target, FilesOf(connection, head.Id)));
        }
    }

    /// <summary>Writes <paramref name="record"/> in place of the one of its id, in one transaction.</summary>
    public void Write(ActionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            var connection = Connection();
            using var transaction = connection.BeginTransaction();
            Delete(connection, transaction, record.Id);
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO actions (id, output, key, kind, target, recorded_at) " +
                    "VALUES ($id, $output, $key, $kind, $target, $at)";
                command.Parameters.AddWithValue("$id", record.Id);
                command.Parameters.AddWithValue("$output", record.Output);
                command.Parameters.AddWithValue("$key", record.Key);
                command.Parameters.AddWithValue("$kind", (int)record.Kind);
                command.Parameters.AddWithValue("$target", (object?)record.Target ?? DBNull.Value);
                command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                command.ExecuteNonQuery();
            }

            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO action_files (action, path, digest, role) VALUES ($id, $path, $digest, $role)";
                var path = command.Parameters.Add("$path", SqliteType.Text);
                var digest = command.Parameters.Add("$digest", SqliteType.Text);
                var role = command.Parameters.Add("$role", SqliteType.Integer);
                command.Parameters.AddWithValue("$id", record.Id);
                foreach (var file in record.Files)
                {
                    (path.Value, digest.Value, role.Value) = (file.Path, file.Digest, (int)file.Role);
                    command.ExecuteNonQuery();
                }
            }

            transaction.Commit();
        }
    }

    /// <summary>Removes the record of the action <paramref name="id"/>, if there is one.</summary>
    public void Delete(string id)
    {
        lock (_gate)
        {
            var connection = Connection();
            using var transaction = connection.BeginTransaction();
            Delete(connection, transaction, id);
            transaction.Commit();
        }
    }

    /// <summary>The test <paramref name="label"/> of <paramref name="configuration"/>, or null when nothing is known of it.</summary>
    public TestRecord? ReadTest(string configuration, string label)
    {
        lock (_gate)
        {
            using var command = Connection().CreateCommand();
            command.CommandText = "SELECT passed, failed FROM tests WHERE configuration = $configuration AND label = $label";
            command.Parameters.AddWithValue("$configuration", configuration);
            command.Parameters.AddWithValue("$label", label);
            using var reader = command.ExecuteReader();
            return reader.Read()
                ? new TestRecord(configuration, label, reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1) != 0)
                : null;
        }
    }

    /// <summary>Every test record, ordered by configuration and label.</summary>
    public IReadOnlyList<TestRecord> AllTests()
    {
        lock (_gate)
        {
            using var command = Connection().CreateCommand();
            command.CommandText = "SELECT configuration, label, passed, failed FROM tests ORDER BY configuration, label";
            using var reader = command.ExecuteReader();
            var records = new List<TestRecord>();
            while (reader.Read())
            {
                records.Add(new TestRecord(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetInt64(3) != 0));
            }

            return records;
        }
    }

    /// <summary>Records the pass of a test, or forgets it when <paramref name="key"/> is null; its failure stays as it was.</summary>
    public void WritePass(string configuration, string label, string? key) =>
        WriteTest(configuration, label, setPassed: true, (object?)key ?? DBNull.Value, setFailed: false, 0);

    /// <summary>Records whether the last run of a test failed; its pass stays as it was.</summary>
    public void WriteFailed(string configuration, string label, bool failed) =>
        WriteTest(configuration, label, setPassed: false, DBNull.Value, setFailed: true, failed ? 1 : 0);

    private void WriteTest(string configuration, string label, bool setPassed, object passed, bool setFailed, int failed)
    {
        lock (_gate)
        {
            var connection = Connection();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // Sets the columns asked for and keeps the other; a record that holds neither a pass nor a failure says
            // nothing, so it goes.
            command.CommandText = """
                INSERT INTO tests (configuration, label, passed, failed, recorded_at)
                    VALUES ($configuration, $label, CASE WHEN $setPassed THEN $passed END, CASE WHEN $setFailed THEN $failed ELSE 0 END, $at)
                    ON CONFLICT (configuration, label) DO UPDATE SET
                        passed = CASE WHEN $setPassed THEN $passed ELSE passed END,
                        failed = CASE WHEN $setFailed THEN $failed ELSE failed END,
                        recorded_at = $at;
                DELETE FROM tests WHERE configuration = $configuration AND label = $label AND passed IS NULL AND failed = 0;
                """;
            command.Parameters.AddWithValue("$configuration", configuration);
            command.Parameters.AddWithValue("$label", label);
            command.Parameters.AddWithValue("$setPassed", setPassed ? 1 : 0);
            command.Parameters.AddWithValue("$passed", passed);
            command.Parameters.AddWithValue("$setFailed", setFailed ? 1 : 0);
            command.Parameters.AddWithValue("$failed", failed);
            command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    /// <summary>
    /// Why the database at <paramref name="path"/> cannot serve as an index, without changing it: null when it can, or
    /// when there is none.
    /// </summary>
    public static string? Problem(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            connection.Open();
            var version = UserVersion(connection);
            return version == Schema ? null : $"its schema is {version}, and this Tazel reads {Schema}";
        }
        catch (SqliteException error)
        {
            return $"it does not open as SQLite: {error.Message}";
        }
    }

    /// <summary>Removes the database at <paramref name="path"/> with its journal files, if there is one.</summary>
    public static void Remove(string path)
    {
        // File.Delete takes a file that is not there, but not a directory that is not: .tazel/ of a module never built.
        if (!Directory.Exists(System.IO.Path.GetDirectoryName(path)))
        {
            return;
        }

        foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
        {
            File.Delete(file);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _connection?.Dispose();
            _connection = null;
        }
    }

    private SqliteConnection Connection()
    {
        if (_connection is not null)
        {
            return _connection;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        if (Problem(Path) is { } problem)
        {
            Remove(Path);
            _said?.Invoke($"{Path} was replaced by an empty index ({problem}); every action runs once");
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();
        if (UserVersion(connection) == 0)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE actions (
                    id TEXT PRIMARY KEY, output TEXT NOT NULL, key TEXT NOT NULL, kind INTEGER NOT NULL, target TEXT,
                    recorded_at INTEGER NOT NULL) WITHOUT ROWID;
                CREATE TABLE action_files (
                    action TEXT NOT NULL, path TEXT NOT NULL, digest TEXT NOT NULL, role INTEGER NOT NULL,
                    PRIMARY KEY (action, path)) WITHOUT ROWID;
                CREATE TABLE tests (
                    configuration TEXT NOT NULL, label TEXT NOT NULL, passed TEXT, failed INTEGER NOT NULL,
                    recorded_at INTEGER NOT NULL, PRIMARY KEY (configuration, label)) WITHOUT ROWID;
                PRAGMA user_version = 2;
                """;
            command.ExecuteNonQuery();
        }

        _connection = connection;
        return connection;
    }

    private static List<RecordedFile> FilesOf(SqliteConnection connection, string id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, digest, role FROM action_files WHERE action = $id ORDER BY path";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        var files = new List<RecordedFile>();
        while (reader.Read())
        {
            files.Add(new RecordedFile(reader.GetString(0), reader.GetString(1), (RecordedRole)reader.GetInt32(2)));
        }

        return files;
    }

    private static void Delete(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM action_files WHERE action = $id; DELETE FROM actions WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private static long UserVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return (long)command.ExecuteScalar()!;
    }
}
