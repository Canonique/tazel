// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Canonique.Tazel.Lock;

/// <summary>Root dependency request recorded in <c>LOCK.sqlite3</c>.</summary>
/// <param name="Group">The module group.</param>
/// <param name="Module">The module name.</param>
/// <param name="VersionRange">The requested version or SemVer range.</param>
/// <param name="Alias">Optional repository alias.</param>
/// <param name="Registry">Optional pinned registry name.</param>
public sealed record LockRequest(string Group, string Module, string VersionRange, string? Alias, string? Registry)
{
    /// <summary>Canonical <c>group:module</c> key.</summary>
    public string Key => $"{Group}:{Module}";
}

/// <summary>Resolved module entry recorded in <c>LOCK.sqlite3</c>.</summary>
/// <param name="Group">The module group.</param>
/// <param name="Module">The module name.</param>
/// <param name="Version">The normalized SemVer version.</param>
/// <param name="Alias">Optional repository alias.</param>
/// <param name="SourceKind">One of <c>registry</c>, <c>local</c>, or <c>directory</c>.</param>
/// <param name="Registry">The registry name when <paramref name="SourceKind"/> is <c>registry</c>.</param>
/// <param name="ArchiveSha256">SHA-256 hex digest of the module archive (or empty for directory modules).</param>
/// <param name="ManifestSha256">SHA-256 hex digest of the manifest or <c>MODULE.csx</c>.</param>
/// <param name="LocalPath">Relative path when <paramref name="SourceKind"/> is <c>local</c> or <c>directory</c>.</param>
public sealed record LockModule(
    string Group,
    string Module,
    string Version,
    string? Alias,
    string SourceKind,
    string? Registry,
    string ArchiveSha256,
    string ManifestSha256,
    string? LocalPath)
{
    /// <summary>Canonical <c>group:module</c> key.</summary>
    public string Key => $"{Group}:{Module}";
}

/// <summary>Directed dependency edge between two resolved modules.</summary>
/// <param name="FromGroup">The requesting module's group.</param>
/// <param name="FromModule">The requesting module's name.</param>
/// <param name="ToGroup">The dependency's group.</param>
/// <param name="ToModule">The dependency's name.</param>
/// <param name="VersionRange">The requested version or range.</param>
public sealed record LockEdge(string FromGroup, string FromModule, string ToGroup, string ToModule, string VersionRange);

/// <summary>Fetched binary toolchain pinned per host in <c>LOCK.sqlite3</c>.</summary>
/// <param name="Kind">Toolchain family (<c>zig</c> or <c>llvm</c>).</param>
/// <param name="Version">Exact toolchain version.</param>
/// <param name="Host">Canonical host platform key (for example <c>x86_64-linux</c>).</param>
/// <param name="Url">Archive download URL.</param>
/// <param name="Sha256">Expected 64-character lowercase SHA-256 hex digest.</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "Lockfile records store raw URL strings verbatim for deterministic SQLite serialization.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "Lockfile records store raw URL strings verbatim for deterministic SQLite serialization.")]
public sealed record LockToolchain(string Kind, string Version, string Host, string Url, string Sha256);

/// <summary>Resolved plugin entry recorded in <c>LOCK.sqlite3</c> (schema v3+).</summary>
/// <param name="Group">The plugin's reverse-DNS group.</param>
/// <param name="Plugin">The plugin's name.</param>
/// <param name="Version">The normalized NuGet version.</param>
/// <param name="SourceKind">One of <c>registry</c> or <c>local</c>.</param>
/// <param name="Registry">The registry name when <paramref name="SourceKind"/> is <c>registry</c>.</param>
/// <param name="ArchiveSha256">SHA-256 hex digest of the plugin archive.</param>
/// <param name="ManifestSha256">SHA-256 hex digest of the plugin manifest.</param>
/// <param name="LocalPath">Relative path when <paramref name="SourceKind"/> is <c>local</c>.</param>
public sealed record LockPlugin(
    string Group,
    string Plugin,
    string Version,
    string SourceKind,
    string? Registry,
    string ArchiveSha256,
    string ManifestSha256,
    string? LocalPath)
{
    /// <summary>Canonical <c>group:plugin</c> key.</summary>
    public string Key => $"{Group}:{Plugin}";
}

/// <summary>Complete semantic contents of a <c>LOCK.sqlite3</c> lockfile.</summary>
/// <param name="TazelVersion">Legacy v1/v2 metadata field (empty in schema v3+ to avoid noisy diffs across patch releases).</param>
/// <param name="RootGroup">The root module's group.</param>
/// <param name="RootModule">The root module's name.</param>
/// <param name="RootVersion">The root module's version.</param>
/// <param name="Requests">Root dependency requests.</param>
/// <param name="Modules">Resolved modules.</param>
/// <param name="Edges">Directed dependency edges.</param>
/// <param name="Toolchains">Pinned fetched binary toolchains per host.</param>
/// <param name="Plugins">Pinned plugins (schema v3+).</param>
public sealed record LockDocument(
    string TazelVersion,
    string RootGroup,
    string RootModule,
    string RootVersion,
    IReadOnlyList<LockRequest> Requests,
    IReadOnlyList<LockModule> Modules,
    IReadOnlyList<LockEdge> Edges,
    IReadOnlyList<LockToolchain>? Toolchains = null,
    IReadOnlyList<LockPlugin>? Plugins = null)
{
    /// <summary>Pinned fetched toolchains (never null).</summary>
    public IReadOnlyList<LockToolchain> PinnedToolchains => Toolchains ?? [];

    /// <summary>Pinned plugins (never null).</summary>
    public IReadOnlyList<LockPlugin> PinnedPlugins => Plugins ?? [];
}

/// <summary>One module change between two lockfiles.</summary>
/// <param name="Kind">One of <c>added</c>, <c>removed</c>, or <c>changed</c>.</param>
/// <param name="Key">Canonical <c>group:module</c> key.</param>
/// <param name="OldVersion">Previous version, or <see langword="null"/> when added.</param>
/// <param name="NewVersion">New version, or <see langword="null"/> when removed.</param>
public sealed record LockDiffEntry(string Kind, string Key, string? OldVersion, string? NewVersion);

/// <summary>Reads, writes, exports, diffs, and verifies deterministic <c>LOCK.sqlite3</c> files.</summary>
public static class Lockfile
{
    /// <summary>The canonical lockfile name at the module root.</summary>
    public static string FileName { get; } = "LOCK.sqlite3";

    /// <summary>The SQLite <c>user_version</c> schema version written by this release.</summary>
    public static int SchemaVersion { get; } = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Writes <paramref name="document"/> to <paramref name="path"/> deterministically using fixed page size, sorted
    /// inserts, <c>VACUUM INTO</c>, and atomic replacement.
    /// </summary>
    /// <param name="path">Destination path for <c>LOCK.sqlite3</c>.</param>
    /// <param name="document">The lockfile contents.</param>
    public static void Write(string path, LockDocument document)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(document);

        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);

        var tempSource = Path.Combine(dir, $".lock-src-{Guid.NewGuid():N}.sqlite3");
        var tempPacked = Path.Combine(dir, $".lock-out-{Guid.NewGuid():N}.sqlite3");
        try
        {
            WriteUnpackedDatabase(tempSource, document);
            PackDatabase(tempSource, tempPacked);
            File.Move(tempPacked, fullPath, overwrite: true);
        }
        finally
        {
            TryDelete(tempSource);
            TryDelete(tempPacked);
        }
    }

    /// <summary>Reads a <c>LOCK.sqlite3</c> file in read-only mode and validates its schema version.</summary>
    /// <param name="path">Path to <c>LOCK.sqlite3</c>.</param>
    public static LockDocument Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"lockfile not found: {path}");
        }

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        var version = ReadUserVersion(conn);
        if (version is not (1 or 2 or 3))
        {
            throw new InvalidOperationException(
                $"unsupported LOCK.sqlite3 schema version {version} (expected {SchemaVersion})");
        }

        var meta = ReadMeta(conn);
        var requests = ReadRequests(conn);
        var modules = ReadModules(conn);
        var edges = ReadEdges(conn);
        var toolchains = version >= 2 ? ReadToolchains(conn) : [];
        var plugins = version >= 3 ? ReadPlugins(conn) : [];

        return new LockDocument(
            meta.GetValueOrDefault("tazel_version", ""),
            meta.GetValueOrDefault("root_group", ""),
            meta.GetValueOrDefault("root_module", ""),
            meta.GetValueOrDefault("root_version", ""),
            requests,
            modules,
            edges,
            toolchains,
            plugins);
    }

    /// <summary>Exports <paramref name="document"/> as canonical deterministic JSON.</summary>
    /// <param name="document">The lockfile contents.</param>
    public static string ExportJson(LockDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var canonical = Canonicalize(document);
        return JsonSerializer.Serialize(canonical, JsonOptions);
    }

    /// <summary>Computes a deterministic semantic diff between <paramref name="baseline"/> and <paramref name="target"/>.</summary>
    /// <param name="baseline">The baseline lockfile, or <see langword="null"/> when none existed.</param>
    /// <param name="target">The target lockfile.</param>
    public static IReadOnlyList<LockDiffEntry> Diff(LockDocument? baseline, LockDocument target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var oldMap = (baseline?.Modules ?? []).ToDictionary(m => m.Key, StringComparer.Ordinal);
        var newMap = target.Modules.ToDictionary(m => m.Key, StringComparer.Ordinal);
        var allKeys = oldMap.Keys.Union(newMap.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal);

        var entries = new List<LockDiffEntry>();
        foreach (var key in allKeys)
        {
            var hasOld = oldMap.TryGetValue(key, out var oldMod);
            var hasNew = newMap.TryGetValue(key, out var newMod);
            if (!hasOld && hasNew)
            {
                entries.Add(new LockDiffEntry("added", key, null, newMod!.Version));
            }
            else if (hasOld && !hasNew)
            {
                entries.Add(new LockDiffEntry("removed", key, oldMod!.Version, null));
            }
            else if (hasOld && hasNew && !SameModuleState(oldMod!, newMod!))
            {
                entries.Add(new LockDiffEntry("changed", key, oldMod!.Version, newMod!.Version));
            }
        }

        return entries;
    }

    /// <summary>Formats <paramref name="diff"/> as a GitHub-flavored Markdown table.</summary>
    /// <param name="diff">The diff entries.</param>
    public static string FormatDiffMarkdown(IReadOnlyList<LockDiffEntry> diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        if (diff.Count == 0)
        {
            return "No module changes.\n";
        }

        var sb = new StringBuilder();
        sb.AppendLine("| Change | Module | Before | After |");
        sb.AppendLine("| --- | --- | --- | --- |");
        foreach (var entry in diff)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {entry.Kind} | `{entry.Key}` | {entry.OldVersion ?? "—"} | {entry.NewVersion ?? "—"} |");
        }

        return sb.ToString();
    }

    /// <summary>Verifies <paramref name="document"/> against <paramref name="currentRequests"/> and checks graph integrity.</summary>
    /// <param name="document">The lockfile to verify.</param>
    /// <param name="currentRequests">The current root <c>MODULE.csx</c> dependency requests.</param>
    public static IReadOnlyList<string> Verify(LockDocument document, IReadOnlyList<LockRequest> currentRequests)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(currentRequests);

        var errors = new List<string>();
        VerifyRequestsMatch(document.Requests, currentRequests, errors);
        VerifyModulesAndEdges(document, errors);
        return errors;
    }

    private static LockDocument Canonicalize(LockDocument doc) => new(
        "",
        doc.RootGroup,
        doc.RootModule,
        doc.RootVersion,
        [.. doc.Requests.OrderBy(r => r.Group, StringComparer.Ordinal).ThenBy(r => r.Module, StringComparer.Ordinal)],
        [.. doc.Modules.OrderBy(m => m.Group, StringComparer.Ordinal).ThenBy(m => m.Module, StringComparer.Ordinal)],
        [.. doc.Edges
            .OrderBy(e => e.FromGroup, StringComparer.Ordinal)
            .ThenBy(e => e.FromModule, StringComparer.Ordinal)
            .ThenBy(e => e.ToGroup, StringComparer.Ordinal)
            .ThenBy(e => e.ToModule, StringComparer.Ordinal)],
        [.. doc.PinnedToolchains
            .OrderBy(t => t.Kind, StringComparer.Ordinal)
            .ThenBy(t => t.Version, StringComparer.Ordinal)
            .ThenBy(t => t.Host, StringComparer.Ordinal)],
        [.. doc.PinnedPlugins
            .OrderBy(p => p.Group, StringComparer.Ordinal)
            .ThenBy(p => p.Plugin, StringComparer.Ordinal)]);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "SchemaVersion is a compile-time constant integer.")]
    private static void WriteUnpackedDatabase(string path, LockDocument document)
    {
        var canonical = Canonicalize(document);
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();
        using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = $"PRAGMA page_size = 4096; PRAGMA journal_mode = DELETE; PRAGMA user_version = {SchemaVersion};";
            pragmaCmd.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        CreateSchema(conn, tx);
        InsertMeta(conn, tx, canonical);
        InsertRequests(conn, tx, canonical.Requests);
        InsertModules(conn, tx, canonical.Modules);
        InsertEdges(conn, tx, canonical.Edges);
        InsertToolchains(conn, tx, canonical.PinnedToolchains);
        InsertPlugins(conn, tx, canonical.PinnedPlugins);
        tx.Commit();
    }

    private static void PackDatabase(string sourcePath, string targetPath)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "VACUUM INTO $target;";
        cmd.Parameters.AddWithValue("$target", targetPath);
        cmd.ExecuteNonQuery();
    }

    private static void CreateSchema(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE requests (
                group_name TEXT NOT NULL,
                module_name TEXT NOT NULL,
                version_range TEXT NOT NULL,
                alias TEXT,
                registry TEXT,
                PRIMARY KEY (group_name, module_name)
            ) WITHOUT ROWID;
            CREATE TABLE modules (
                group_name TEXT NOT NULL,
                module_name TEXT NOT NULL,
                version TEXT NOT NULL,
                alias TEXT,
                source_kind TEXT NOT NULL,
                registry TEXT,
                archive_sha256 TEXT NOT NULL,
                manifest_sha256 TEXT NOT NULL,
                local_path TEXT,
                PRIMARY KEY (group_name, module_name)
            ) WITHOUT ROWID;
            CREATE TABLE edges (
                from_group TEXT NOT NULL,
                from_module TEXT NOT NULL,
                to_group TEXT NOT NULL,
                to_module TEXT NOT NULL,
                version_range TEXT NOT NULL,
                PRIMARY KEY (from_group, from_module, to_group, to_module)
            ) WITHOUT ROWID;
            CREATE TABLE toolchains (
                kind TEXT NOT NULL,
                version TEXT NOT NULL,
                host TEXT NOT NULL,
                url TEXT NOT NULL,
                sha256 TEXT NOT NULL,
                PRIMARY KEY (kind, version, host)
            ) WITHOUT ROWID;
            CREATE TABLE plugins (
                group_name TEXT NOT NULL,
                plugin_name TEXT NOT NULL,
                version TEXT NOT NULL,
                source_kind TEXT NOT NULL,
                registry TEXT,
                archive_sha256 TEXT NOT NULL,
                manifest_sha256 TEXT NOT NULL,
                local_path TEXT,
                PRIMARY KEY (group_name, plugin_name)
            ) WITHOUT ROWID;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void InsertPlugins(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<LockPlugin> plugins)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO plugins (group_name, plugin_name, version, source_kind, registry, archive_sha256, manifest_sha256, local_path)
            VALUES ($g, $p, $v, $s, $r, $as, $ms, $lp);
            """;
        var pg = cmd.Parameters.Add("$g", SqliteType.Text);
        var pp = cmd.Parameters.Add("$p", SqliteType.Text);
        var pv = cmd.Parameters.Add("$v", SqliteType.Text);
        var ps = cmd.Parameters.Add("$s", SqliteType.Text);
        var pr = cmd.Parameters.Add("$r", SqliteType.Text);
        var pas = cmd.Parameters.Add("$as", SqliteType.Text);
        var pms = cmd.Parameters.Add("$ms", SqliteType.Text);
        var plp = cmd.Parameters.Add("$lp", SqliteType.Text);

        foreach (var plugin in plugins)
        {
            pg.Value = plugin.Group;
            pp.Value = plugin.Plugin;
            pv.Value = plugin.Version;
            ps.Value = plugin.SourceKind;
            pr.Value = (object?)plugin.Registry ?? DBNull.Value;
            pas.Value = plugin.ArchiveSha256;
            pms.Value = plugin.ManifestSha256;
            plp.Value = (object?)plugin.LocalPath ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static List<LockPlugin> ReadPlugins(SqliteConnection conn)
    {
        var list = new List<LockPlugin>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_name, plugin_name, version, source_kind, registry, archive_sha256, manifest_sha256, local_path
            FROM plugins
            ORDER BY group_name, plugin_name;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new LockPlugin(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return list;
    }

    private static void InsertToolchains(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<LockToolchain> toolchains)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO toolchains (kind, version, host, url, sha256) VALUES ($k, $v, $h, $u, $s);";
        var pk = cmd.Parameters.Add("$k", SqliteType.Text);
        var pv = cmd.Parameters.Add("$v", SqliteType.Text);
        var ph = cmd.Parameters.Add("$h", SqliteType.Text);
        var pu = cmd.Parameters.Add("$u", SqliteType.Text);
        var ps = cmd.Parameters.Add("$s", SqliteType.Text);
        foreach (var tc in toolchains)
        {
            pk.Value = tc.Kind;
            pv.Value = tc.Version;
            ph.Value = tc.Host;
            pu.Value = tc.Url;
            ps.Value = tc.Sha256;
            cmd.ExecuteNonQuery();
        }
    }

    private static List<LockToolchain> ReadToolchains(SqliteConnection conn)
    {
        var list = new List<LockToolchain>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT kind, version, host, url, sha256 FROM toolchains ORDER BY kind, version, host;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new LockToolchain(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4)));
        }

        return list;
    }

    private static void InsertMeta(SqliteConnection conn, SqliteTransaction tx, LockDocument doc)
    {
        // Schema v3 omits tazel_version so upgrading patch versions of Tazel never produces noisy lockfile diffs.
        (string Key, string Value)[] rows =
        [
            ("root_group", doc.RootGroup),
            ("root_module", doc.RootModule),
            ("root_version", doc.RootVersion),
            ("schema_version", SchemaVersion.ToString(CultureInfo.InvariantCulture)),
        ];

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($k, $v);";
        var pk = cmd.Parameters.Add("$k", SqliteType.Text);
        var pv = cmd.Parameters.Add("$v", SqliteType.Text);
        foreach (var (k, v) in rows)
        {
            pk.Value = k;
            pv.Value = v;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertRequests(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<LockRequest> requests)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO requests (group_name, module_name, version_range, alias, registry) VALUES ($g, $m, $v, $a, $r);";
        var pg = cmd.Parameters.Add("$g", SqliteType.Text);
        var pm = cmd.Parameters.Add("$m", SqliteType.Text);
        var pv = cmd.Parameters.Add("$v", SqliteType.Text);
        var pa = cmd.Parameters.Add("$a", SqliteType.Text);
        var pr = cmd.Parameters.Add("$r", SqliteType.Text);

        foreach (var req in requests)
        {
            pg.Value = req.Group;
            pm.Value = req.Module;
            pv.Value = req.VersionRange;
            pa.Value = (object?)req.Alias ?? DBNull.Value;
            pr.Value = (object?)req.Registry ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertModules(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<LockModule> modules)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO modules (group_name, module_name, version, alias, source_kind, registry, archive_sha256, manifest_sha256, local_path)
            VALUES ($g, $m, $v, $a, $s, $r, $as, $ms, $lp);
            """;
        var pg = cmd.Parameters.Add("$g", SqliteType.Text);
        var pm = cmd.Parameters.Add("$m", SqliteType.Text);
        var pv = cmd.Parameters.Add("$v", SqliteType.Text);
        var pa = cmd.Parameters.Add("$a", SqliteType.Text);
        var ps = cmd.Parameters.Add("$s", SqliteType.Text);
        var pr = cmd.Parameters.Add("$r", SqliteType.Text);
        var pas = cmd.Parameters.Add("$as", SqliteType.Text);
        var pms = cmd.Parameters.Add("$ms", SqliteType.Text);
        var plp = cmd.Parameters.Add("$lp", SqliteType.Text);

        foreach (var mod in modules)
        {
            pg.Value = mod.Group;
            pm.Value = mod.Module;
            pv.Value = mod.Version;
            pa.Value = (object?)mod.Alias ?? DBNull.Value;
            ps.Value = mod.SourceKind;
            pr.Value = (object?)mod.Registry ?? DBNull.Value;
            pas.Value = mod.ArchiveSha256;
            pms.Value = mod.ManifestSha256;
            plp.Value = (object?)mod.LocalPath ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertEdges(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<LockEdge> edges)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO edges (from_group, from_module, to_group, to_module, version_range) VALUES ($fg, $fm, $tg, $tm, $vr);";
        var pfg = cmd.Parameters.Add("$fg", SqliteType.Text);
        var pfm = cmd.Parameters.Add("$fm", SqliteType.Text);
        var ptg = cmd.Parameters.Add("$tg", SqliteType.Text);
        var ptm = cmd.Parameters.Add("$tm", SqliteType.Text);
        var pvr = cmd.Parameters.Add("$vr", SqliteType.Text);

        foreach (var edge in edges)
        {
            pfg.Value = edge.FromGroup;
            pfm.Value = edge.FromModule;
            ptg.Value = edge.ToGroup;
            ptm.Value = edge.ToModule;
            pvr.Value = edge.VersionRange;
            cmd.ExecuteNonQuery();
        }
    }

    private static int ReadUserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, string> ReadMeta(SqliteConnection conn)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta ORDER BY key;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetString(0)] = reader.GetString(1);
        }

        return map;
    }

    private static List<LockRequest> ReadRequests(SqliteConnection conn)
    {
        var list = new List<LockRequest>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT group_name, module_name, version_range, alias, registry FROM requests ORDER BY group_name, module_name;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new LockRequest(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return list;
    }

    private static List<LockModule> ReadModules(SqliteConnection conn)
    {
        var list = new List<LockModule>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_name, module_name, version, alias, source_kind, registry, archive_sha256, manifest_sha256, local_path
            FROM modules
            ORDER BY group_name, module_name;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new LockModule(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return list;
    }

    private static List<LockEdge> ReadEdges(SqliteConnection conn)
    {
        var list = new List<LockEdge>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT from_group, from_module, to_group, to_module, version_range FROM edges ORDER BY from_group, from_module, to_group, to_module;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new LockEdge(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4)));
        }

        return list;
    }

    private static bool SameModuleState(LockModule a, LockModule b) =>
        string.Equals(a.Version, b.Version, StringComparison.Ordinal) &&
        string.Equals(a.SourceKind, b.SourceKind, StringComparison.Ordinal) &&
        string.Equals(a.Registry, b.Registry, StringComparison.Ordinal) &&
        string.Equals(a.ArchiveSha256, b.ArchiveSha256, StringComparison.Ordinal) &&
        string.Equals(a.ManifestSha256, b.ManifestSha256, StringComparison.Ordinal);

    private static void VerifyRequestsMatch(
        IReadOnlyList<LockRequest> locked, IReadOnlyList<LockRequest> current, List<string> errors)
    {
        var lockedMap = locked.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var currentMap = current.ToDictionary(r => r.Key, StringComparer.Ordinal);

        foreach (var req in current)
        {
            if (!lockedMap.TryGetValue(req.Key, out var recorded))
            {
                errors.Add($"root request '{req.Key}' ({req.VersionRange}) is missing from LOCK.sqlite3");
            }
            else if (recorded != req)
            {
                errors.Add($"root request '{req.Key}' changed since LOCK.sqlite3 was written");
            }
        }

        foreach (var req in locked)
        {
            if (!currentMap.ContainsKey(req.Key))
            {
                errors.Add($"stale root request '{req.Key}' in LOCK.sqlite3 is no longer in MODULE.csx");
            }
        }
    }

    private static void VerifyModulesAndEdges(LockDocument doc, List<string> errors)
    {
        var known = doc.Modules.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
        var rootKey = $"{doc.RootGroup}:{doc.RootModule}";

        foreach (var req in doc.Requests)
        {
            if (!known.Contains(req.Key))
            {
                errors.Add($"resolved module '{req.Key}' is missing from LOCK.sqlite3");
            }
        }

        foreach (var edge in doc.Edges)
        {
            var fromKey = $"{edge.FromGroup}:{edge.FromModule}";
            var toKey = $"{edge.ToGroup}:{edge.ToModule}";
            if (!string.Equals(fromKey, rootKey, StringComparison.Ordinal) && !known.Contains(fromKey))
            {
                errors.Add($"dangling edge source '{fromKey}' in LOCK.sqlite3");
            }

            if (!known.Contains(toKey))
            {
                errors.Add($"dangling edge target '{toKey}' in LOCK.sqlite3");
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort temporary file cleanup.
        }
    }
}
