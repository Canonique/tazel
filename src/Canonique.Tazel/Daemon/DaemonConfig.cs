// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Canonique.Tazel.Daemon;

/// <summary>How <c>TAZEL_DAEMON</c> controls automatic daemon use.</summary>
internal enum DaemonMode
{
    Auto,
    Start,
    Off,
}

/// <summary>Resolved daemon paths and limits for the current Tazel installation and user.</summary>
internal sealed record DaemonConfig(
    string DirectoryPath,
    string SocketPath,
    string MetadataPath,
    string ExecutablePath,
    string AssemblyMvid,
    DaemonMode Mode,
    int IdleMinutes,
    long MaxHeapBytes)
{
    public const int DefaultIdleMinutes = 180;
    public const long DefaultMaxHeapBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// The assembly that this process was started from, as <see cref="StampOf"/> says it. The client in C cannot read the
    /// <see cref="AssemblyMvid"/>, so this is what a client and the daemon compare before a command runs.
    /// </summary>
    public string Build { get; init; } = StampOf(typeof(DaemonConfig).Assembly.Location);

    /// <summary>Builds the daemon configuration from the current process environment and user <c>tazel_settings.txt</c>.</summary>
    public static DaemonConfig FromEnvironment(string? executableOverride = null)
    {
        var userSettings = TryReadUserSettings();
        var executable = Path.GetFullPath(executableOverride ?? ResolveExecutable());
        var hash = HashInstallPath(executable);
        var dir = ResolveDirectory(userSettings?.Daemon.Directory);
        var mvid = typeof(DaemonConfig).Assembly.ManifestModule.ModuleVersionId.ToString("N");

        var envIdle = Environment.GetEnvironmentVariable("TAZEL_DAEMON_IDLE_MINUTES");
        var idleMinutes = !string.IsNullOrWhiteSpace(envIdle)
            ? ParseIdleMinutes(envIdle)
            : userSettings?.Daemon.IdleMinutes ?? DefaultIdleMinutes;

        // Precedence: TAZEL_DAEMON_MAX_HEAP > [Daemon] MaxHeap > [DotNET] GCHeapHardLimit > DefaultMaxHeapBytes.
        var envHeap = Environment.GetEnvironmentVariable("TAZEL_DAEMON_MAX_HEAP");
        long maxHeapBytes;
        if (!string.IsNullOrWhiteSpace(envHeap))
        {
            maxHeapBytes = ParseHeapSize(envHeap);
        }
        else if (userSettings?.Daemon.MaxHeapBytes is { } daemonHeap)
        {
            maxHeapBytes = daemonHeap;
        }
        else if (userSettings is not null &&
                 userSettings.DotnetSettings.TryGetValue("GCHeapHardLimit", out var dotnetHeap) &&
                 dotnetHeap.Value is ulong heapUlong && heapUlong > 0 && heapUlong <= long.MaxValue)
        {
            maxHeapBytes = (long)heapUlong;
        }
        else
        {
            maxHeapBytes = DefaultMaxHeapBytes;
        }

        return new DaemonConfig(
            dir,
            Path.Combine(dir, $"{hash}.sock"),
            Path.Combine(dir, $"{hash}.json"),
            executable,
            mvid,
            ParseMode(Environment.GetEnvironmentVariable("TAZEL_DAEMON")),
            idleMinutes,
            maxHeapBytes);
    }

    private static Dsl.Settings.TazelSettings? TryReadUserSettings()
    {
        try
        {
            return Dsl.Settings.TazelSettingsFile.ReadUserOnly();
        }
        catch (Dsl.Settings.TazelSettingsException)
        {
            // Invalid user settings are reported by command execution, not swallowed silently here.
            return null;
        }
    }

    /// <summary>Ensures the daemon directory exists with user-only permissions (0700 on Unix, protected user-only DACL on Windows).</summary>
    public void EnsureDirectory()
    {
        Directory.CreateDirectory(DirectoryPath);
        DaemonPeerCredentials.RestrictToCurrentUser(DirectoryPath, isDirectory: true);
    }

    /// <summary>
    /// The size of an assembly, the time it was written in steps of 100 ns since 1970, and the time stamp in its header, in
    /// which the compiler puts a hash of the assembly; nothing when there is no such file. <c>FindBuild</c> in
    /// <c>Tazel.Client.c</c> makes the same text.
    /// </summary>
    public static string StampOf(string path)
    {
        if (!File.Exists(path))
        {
            return "";
        }

        var file = new FileInfo(path);
        var ticks = (file.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks;
        return string.Create(CultureInfo.InvariantCulture, $"{file.Length}-{ticks}-{HeaderStampOf(path)}");
    }

    private static uint HeaderStampOf(string path)
    {
        Span<byte> header = stackalloc byte[1024];
        using var file = File.OpenRead(path);
        if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
        {
            return 0;
        }

        var at = BinaryPrimitives.ReadUInt32LittleEndian(header[0x3C..]);
        return at <= header.Length - 12 && header[(int)at..].StartsWith("PE\0\0"u8)
            ? BinaryPrimitives.ReadUInt32LittleEndian(header[((int)at + 8)..])
            : 0;
    }

    /// <summary>Returns the first 16 lowercase hex characters of SHA-256 of <paramref name="installPath"/>.</summary>
    public static string HashInstallPath(string installPath)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(installPath));
        return Convert.ToHexString(bytes.AsSpan(0, 8)).ToLowerInvariant();
    }

    /// <summary>Parses <c>TAZEL_DAEMON</c> (<c>auto</c>, <c>start</c>, or <c>off</c>).</summary>
    public static DaemonMode ParseMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DaemonMode.Auto;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "auto" => DaemonMode.Auto,
            "start" => DaemonMode.Start,
            "off" => DaemonMode.Off,
            _ => DaemonMode.Auto,
        };
    }

    /// <summary>Parses <c>TAZEL_DAEMON_IDLE_MINUTES</c> (default 180; 0 disables idle exit).</summary>
    public static int ParseIdleMinutes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultIdleMinutes;
        }

        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes >= 0
            ? minutes
            : DefaultIdleMinutes;
    }

    /// <summary>Parses <c>TAZEL_DAEMON_MAX_HEAP</c> (unsuffixed = bytes; <c>B</c>, <c>K</c>, <c>M</c>, <c>G</c>, <c>T</c>).</summary>
    public static long ParseHeapSize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultMaxHeapBytes;
        }

        var text = value.Trim().ToLowerInvariant();
        long scale = 1L;
        if (text.EndsWith('t'))
        {
            scale = 1024L * 1024 * 1024 * 1024;
            text = text[..^1];
        }
        else if (text.EndsWith('g'))
        {
            scale = 1024L * 1024 * 1024;
            text = text[..^1];
        }
        else if (text.EndsWith('m'))
        {
            scale = 1024L * 1024;
            text = text[..^1];
        }
        else if (text.EndsWith('k'))
        {
            scale = 1024L;
            text = text[..^1];
        }
        else if (text.EndsWith('b'))
        {
            scale = 1L;
            text = text[..^1];
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0)
        {
            try
            {
                return checked(number * scale);
            }
            catch (OverflowException)
            {
                return DefaultMaxHeapBytes;
            }
        }

        return DefaultMaxHeapBytes;
    }

    private static string ResolveDirectory(string? configuredDirectory) =>
        ResolveDirectory(
            Environment.GetEnvironmentVariable("TAZEL_DAEMON_DIR") is { } explicitDir && !string.IsNullOrWhiteSpace(explicitDir)
                ? explicitDir
                : configuredDirectory,
            Environment.GetEnvironmentVariable("TAZEL_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal static string ResolveDirectory(string? explicitDir, string? tazelHome, string? local)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            return Path.GetFullPath(explicitDir.Trim());
        }

        if (!string.IsNullOrWhiteSpace(tazelHome))
        {
            return Path.Combine(Path.GetFullPath(tazelHome.Trim()), "Daemon");
        }

        if (!string.IsNullOrWhiteSpace(local))
        {
            return Path.Combine(local, "Tazel", "Daemon");
        }

        return Path.Combine(Path.GetTempPath(), $"tazel-daemon-{DaemonPeerCredentials.CurrentUserTag()}");
    }

    private static string ResolveExecutable()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var name = Path.GetFileNameWithoutExtension(processPath);
            if (string.Equals(name, "tazel", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return processPath;
            }
        }

        var assemblyDir = Path.GetDirectoryName(typeof(DaemonConfig).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(assemblyDir))
        {
            var candidate = Path.Combine(assemblyDir, OperatingSystem.IsWindows() ? "tazel.exe" : "tazel");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return processPath ?? typeof(DaemonConfig).Assembly.Location;
    }
}
