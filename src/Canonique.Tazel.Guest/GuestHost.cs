// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Runtime.Versioning;

namespace Canonique.Tazel.Guest;

/// <summary>Kernel, filesystem, and vsock operations used by <see cref="Agent"/> and <see cref="Program"/>.</summary>
internal interface IGuestHost
{
    [SupportedOSPlatform("linux")]
    void Resolve();

    [SupportedOSPlatform("linux")]
    int Mount(string source, string target, string type, ulong flags, string? data);

    void CreateDirectory(string path);

    bool DirectoryExists(string path);

    bool PathExists(string path);

    void CreateSymbolicLink(string path, string target);

    [SupportedOSPlatform("linux")]
    void SetHostName(ReadOnlySpan<byte> name);

    void SetPath(string value);

    string ReadCmdline();

    [SupportedOSPlatform("linux")]
    int Socket();

    [SupportedOSPlatform("linux")]
    int Bind(int fd, Libc.SockaddrVM address);

    [SupportedOSPlatform("linux")]
    int Listen(int fd, int backlog);

    [SupportedOSPlatform("linux")]
    int Accept(int listener);

    [SupportedOSPlatform("linux")]
    Stream OpenStream(int connection);

    [SupportedOSPlatform("linux")]
    string LastError();

    [SupportedOSPlatform("linux")]
    void PowerOff();
}

/// <summary>Production Linux guest host backed directly by <see cref="Libc"/> and the local filesystem.</summary>
internal sealed class LinuxGuestHost : IGuestHost
{
    public static LinuxGuestHost Instance { get; } = new();

    [SupportedOSPlatform("linux")]
    public void Resolve() => Libc.Resolve();

    [SupportedOSPlatform("linux")]
    public int Mount(string source, string target, string type, ulong flags, string? data) =>
        Libc.Mount(source, target, type, flags, data);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public bool PathExists(string path) => Path.Exists(path);

    public void CreateSymbolicLink(string path, string target) => File.CreateSymbolicLink(path, target);

    [SupportedOSPlatform("linux")]
    public void SetHostName(ReadOnlySpan<byte> name) => _ = Libc.SetHostName(name, (nuint)name.Length);

    public void SetPath(string value) => Environment.SetEnvironmentVariable("PATH", value);

    public string ReadCmdline() => File.ReadAllText("/proc/cmdline");

    [SupportedOSPlatform("linux")]
    public int Socket() => Libc.Socket(Libc.AfVsock, Libc.SockStream, 0);

    [SupportedOSPlatform("linux")]
    public int Bind(int fd, Libc.SockaddrVM address) => Libc.Bind(fd, address, 16);

    [SupportedOSPlatform("linux")]
    public int Listen(int fd, int backlog) => Libc.Listen(fd, backlog);

    [SupportedOSPlatform("linux")]
    public int Accept(int listener) => Libc.Accept(listener, IntPtr.Zero, IntPtr.Zero);

    [SupportedOSPlatform("linux")]
    public Stream OpenStream(int connection) => new VsockStream(connection);

    [SupportedOSPlatform("linux")]
    public string LastError() => Libc.LastError();

    [SupportedOSPlatform("linux")]
    public void PowerOff() => Agent.PowerOff();
}
