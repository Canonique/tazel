// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Canonique.Tazel.Dsl.Registries;

namespace Canonique.Tazel.Portal;

/// <summary>Platform keyring backend for storing module registry authentication tokens.</summary>
internal interface IRegistryKeyring
{
    /// <summary>Reads a stored token for <paramref name="cacheKey"/>, or null when not present.</summary>
    string? Read(string cacheKey);

    /// <summary>Stores <paramref name="token"/> under <paramref name="cacheKey"/>.</summary>
    void Write(string cacheKey, string registryName, string token);

    /// <summary>Deletes any stored token for <paramref name="cacheKey"/>, returning true when one was removed.</summary>
    bool Delete(string cacheKey);
}

/// <summary>Thrown when the operating system keyring is unavailable (for example, in a headless session).</summary>
internal sealed class KeyringUnavailableException : Exception
{
    public KeyringUnavailableException(string message)
        : base(message)
    {
    }

    public KeyringUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public KeyringUnavailableException()
    {
    }
}

/// <summary>
/// Resolves, stores, and removes module registry bearer tokens.
/// Precedence: <c>TAZEL_REGISTRY_&lt;NAME&gt;_TOKEN</c> always wins over the system keyring.
/// Keyring entries are keyed by <see cref="RegistryEntry.CacheKey"/> (normalized name + canonical mirror set),
/// so changing a registry's address never sends the old token to the new endpoint.
/// </summary>
internal static class RegistryCredentials
{
    private static readonly AsyncLocal<IRegistryKeyring?> KeyringOverride = new();
    private static readonly AsyncLocal<Func<string, string?>?> EnvOverride = new();

    private static IRegistryKeyring ActiveKeyring => KeyringOverride.Value ?? OsRegistryKeyring.Instance;

    /// <summary>Scopes a fake keyring and optional environment reader for deterministic tests.</summary>
    internal static IDisposable OverrideForTests(IRegistryKeyring? keyring, Func<string, string?>? getEnv = null)
    {
        var prevKeyring = KeyringOverride.Value;
        var prevEnv = EnvOverride.Value;
        KeyringOverride.Value = keyring;
        EnvOverride.Value = getEnv;
        return new Scope(() =>
        {
            KeyringOverride.Value = prevKeyring;
            EnvOverride.Value = prevEnv;
        });
    }

    /// <summary>
    /// Resolves the bearer token for <paramref name="entry"/>: environment variable first, then system keyring.
    /// Returns <see langword="null"/> when neither is set or when the keyring is unavailable during read.
    /// </summary>
    public static string? ResolveToken(RegistryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.TokenEnvironmentVariable is { } variable)
        {
            var envValue = ReadEnv(variable);
            if (!string.IsNullOrWhiteSpace(envValue))
            {
                return envValue.Trim();
            }
        }

        try
        {
            var stored = ActiveKeyring.Read(entry.CacheKey);
            return string.IsNullOrWhiteSpace(stored) ? null : stored.Trim();
        }
        catch (KeyringUnavailableException)
        {
            // Headless CI builds with public registries or env-var tokens must not fail when no keyring exists.
            return null;
        }
    }

    /// <summary>
    /// Stores <paramref name="token"/> for <paramref name="entry"/> in the system keyring.
    /// Refuses to write a plaintext file when no keyring is available and names the environment variable instead.
    /// </summary>
    public static void SaveToken(RegistryEntry entry, string token)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("registry token cannot be empty", nameof(token));
        }

        try
        {
            ActiveKeyring.Write(entry.CacheKey, entry.Name, token.Trim());
        }
        catch (KeyringUnavailableException error)
        {
            throw new KeyringUnavailableException(BuildUnavailableMessage(entry, error.Message), error);
        }
    }

    /// <summary>Removes any stored token for <paramref name="entry"/> from the system keyring.</summary>
    public static bool RemoveToken(RegistryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        try
        {
            return ActiveKeyring.Delete(entry.CacheKey);
        }
        catch (KeyringUnavailableException error)
        {
            throw new KeyringUnavailableException(BuildUnavailableMessage(entry, error.Message), error);
        }
    }

    /// <summary>Returns a redacted display form of a registry token so secrets are never printed to terminal output.</summary>
    public static string Redact(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "<empty>";
        }

        var trimmed = token.Trim();
        return trimmed.Length > 8 ? $"{trimmed[..4]}..." : "<redacted>";
    }

    internal static string BuildUnavailableMessage(RegistryEntry entry, string reason)
    {
        var hint = entry.TokenEnvironmentVariable is { } variable
            ? $"set {variable} in the environment instead"
            : "pass credentials through an environment variable instead";
        return $"system keyring is unavailable ({reason}); Tazel will not write a plaintext credential file — {hint}";
    }

    private static string? ReadEnv(string name) =>
        EnvOverride.Value is { } getter ? getter(name) : Environment.GetEnvironmentVariable(name);

    private sealed class Scope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

/// <summary>
/// OS-native keyring implementation:
/// <list type="bullet">
/// <item>Linux: <c>secret-tool</c> (freedesktop Secret Service / libsecret), passing secrets on stdin only.</item>
/// <item>macOS: native <c>Security.framework</c> generic keychain items.</item>
/// <item>Windows: native Win32 Credential Manager (<c>CredWriteW</c>/<c>CredReadW</c>/<c>CredDeleteW</c>).</item>
/// </list>
/// </summary>
[ExcludeFromCodeCoverage(Justification = "OS-specific keyring P/Invoke and secret-tool driver; logic verified via IRegistryKeyring fakes.")]
internal sealed partial class OsRegistryKeyring : IRegistryKeyring
{
    public static OsRegistryKeyring Instance { get; } = new();

    private const string ServiceName = "tazel-registry";
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int ErrSecDuplicateItem = -25299;
    private const int ErrSecItemNotFound = -25300;
    private const string MacSecurityLibrary = "/System/Library/Frameworks/Security.framework/Security";
    private const string MacCoreFoundationLibrary = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    public string? Read(string cacheKey)
    {
        if (OperatingSystem.IsWindows())
        {
            return ReadWindows(cacheKey);
        }

        if (OperatingSystem.IsMacOS())
        {
            return ReadMacOS(cacheKey);
        }

        if (OperatingSystem.IsLinux())
        {
            return ReadLinux(cacheKey);
        }

        throw new KeyringUnavailableException("no system keyring integration is available on this operating system");
    }

    public void Write(string cacheKey, string registryName, string token)
    {
        if (OperatingSystem.IsWindows())
        {
            WriteWindows(cacheKey, registryName, token);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            WriteMacOS(cacheKey, token);
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            WriteLinux(cacheKey, registryName, token);
            return;
        }

        throw new KeyringUnavailableException("no system keyring integration is available on this operating system");
    }

    public bool Delete(string cacheKey)
    {
        if (OperatingSystem.IsWindows())
        {
            return DeleteWindows(cacheKey);
        }

        if (OperatingSystem.IsMacOS())
        {
            return DeleteMacOS(cacheKey);
        }

        if (OperatingSystem.IsLinux())
        {
            return DeleteLinux(cacheKey);
        }

        throw new KeyringUnavailableException("no system keyring integration is available on this operating system");
    }

    // ------------------------------------------------------------------
    // Linux: libsecret (secret-tool), stdin-only secret transfer
    // ------------------------------------------------------------------

    private static void EnsureLinuxDbus()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
        {
            throw new KeyringUnavailableException("no D-Bus session bus (DBUS_SESSION_BUS_ADDRESS is not set)");
        }
    }

    private static string? ReadLinux(string cacheKey)
    {
        EnsureLinuxDbus();
        var (exitCode, stdout, stderr) = RunSecretTool(null, "lookup", "service", ServiceName, "key", cacheKey);
        if (exitCode == 0)
        {
            return stdout.Trim();
        }

        if (exitCode == 1 && string.IsNullOrWhiteSpace(stderr))
        {
            return null;
        }

        throw new KeyringUnavailableException(string.IsNullOrWhiteSpace(stderr) ? $"secret-tool exited with code {exitCode}" : stderr.Trim());
    }

    private static void WriteLinux(string cacheKey, string registryName, string token)
    {
        EnsureLinuxDbus();
        var (exitCode, _, stderr) = RunSecretTool(
            token,
            "store",
            $"--label=Tazel registry {registryName}",
            "service",
            ServiceName,
            "key",
            cacheKey);
        if (exitCode != 0)
        {
            throw new KeyringUnavailableException(string.IsNullOrWhiteSpace(stderr) ? $"secret-tool store exited with code {exitCode}" : stderr.Trim());
        }
    }

    private static bool DeleteLinux(string cacheKey)
    {
        EnsureLinuxDbus();
        var existing = ReadLinux(cacheKey);
        if (existing is null)
        {
            return false;
        }

        var (exitCode, _, stderr) = RunSecretTool(null, "clear", "service", ServiceName, "key", cacheKey);
        if (exitCode != 0)
        {
            throw new KeyringUnavailableException(string.IsNullOrWhiteSpace(stderr) ? $"secret-tool clear exited with code {exitCode}" : stderr.Trim());
        }

        return true;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunSecretTool(string? stdinText, params string[] arguments)
    {
        var start = new ProcessStartInfo("secret-tool")
        {
            UseShellExecute = false,
            RedirectStandardInput = stdinText is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments)
        {
            start.ArgumentList.Add(arg);
        }

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            throw new KeyringUnavailableException("secret-tool (libsecret) is not installed", error);
        }

        if (process is null)
        {
            throw new KeyringUnavailableException("could not start secret-tool");
        }

        using (process)
        {
            if (stdinText is not null)
            {
                process.StandardInput.Write(stdinText);
                process.StandardInput.Close();
            }

            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(10_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Process exited concurrently.
                }

                throw new KeyringUnavailableException("secret-tool timed out waiting for the keyring");
            }

            return (process.ExitCode, stdout, stderr);
        }
    }

    // ------------------------------------------------------------------
    // macOS: Security.framework Keychain Services
    // ------------------------------------------------------------------

    private static string? ReadMacOS(string cacheKey)
    {
        var serviceBytes = Encoding.UTF8.GetBytes(ServiceName);
        var accountBytes = Encoding.UTF8.GetBytes(cacheKey);
        var status = SecKeychainFindGenericPassword(
            0,
            (uint)serviceBytes.Length,
            serviceBytes,
            (uint)accountBytes.Length,
            accountBytes,
            out var length,
            out var dataPtr,
            out var itemRef);
        if (itemRef != 0)
        {
            CFRelease(itemRef);
        }

        if (status == ErrSecItemNotFound)
        {
            return null;
        }

        if (status != 0)
        {
            throw new KeyringUnavailableException($"macOS Keychain lookup failed with OSStatus {status}");
        }

        try
        {
            if (dataPtr == 0 || length == 0)
            {
                return null;
            }

            var bytes = new byte[length];
            Marshal.Copy(dataPtr, bytes, 0, (int)length);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            if (dataPtr != 0)
            {
                _ = SecKeychainItemFreeContent(0, dataPtr);
            }
        }
    }

    private static void WriteMacOS(string cacheKey, string token)
    {
        var serviceBytes = Encoding.UTF8.GetBytes(ServiceName);
        var accountBytes = Encoding.UTF8.GetBytes(cacheKey);
        var passwordBytes = Encoding.UTF8.GetBytes(token);

        var status = SecKeychainAddGenericPassword(
            0,
            (uint)serviceBytes.Length,
            serviceBytes,
            (uint)accountBytes.Length,
            accountBytes,
            (uint)passwordBytes.Length,
            passwordBytes,
            out var itemRef);
        if (itemRef != 0)
        {
            CFRelease(itemRef);
        }

        if (status == ErrSecDuplicateItem)
        {
            _ = DeleteMacOS(cacheKey);
            status = SecKeychainAddGenericPassword(
                0,
                (uint)serviceBytes.Length,
                serviceBytes,
                (uint)accountBytes.Length,
                accountBytes,
                (uint)passwordBytes.Length,
                passwordBytes,
                out itemRef);
            if (itemRef != 0)
            {
                CFRelease(itemRef);
            }
        }

        if (status != 0)
        {
            throw new KeyringUnavailableException($"macOS Keychain store failed with OSStatus {status}");
        }
    }

    private static bool DeleteMacOS(string cacheKey)
    {
        var serviceBytes = Encoding.UTF8.GetBytes(ServiceName);
        var accountBytes = Encoding.UTF8.GetBytes(cacheKey);
        var status = SecKeychainFindGenericPassword(
            0,
            (uint)serviceBytes.Length,
            serviceBytes,
            (uint)accountBytes.Length,
            accountBytes,
            out _,
            out var dataPtr,
            out var itemRef);
        if (dataPtr != 0)
        {
            _ = SecKeychainItemFreeContent(0, dataPtr);
        }

        if (status == ErrSecItemNotFound)
        {
            return false;
        }

        if (status != 0 || itemRef == 0)
        {
            if (itemRef != 0)
            {
                CFRelease(itemRef);
            }

            throw new KeyringUnavailableException($"macOS Keychain delete lookup failed with OSStatus {status}");
        }

        try
        {
            var deleteStatus = SecKeychainItemDelete(itemRef);
            if (deleteStatus != 0)
            {
                throw new KeyringUnavailableException($"macOS Keychain delete failed with OSStatus {deleteStatus}");
            }

            return true;
        }
        finally
        {
            CFRelease(itemRef);
        }
    }

    // ------------------------------------------------------------------
    // Windows: Credential Manager (advapi32.dll)
    // ------------------------------------------------------------------

    private static string WindowsTargetName(string cacheKey) => $"{ServiceName}:{cacheKey}";

    private static string? ReadWindows(string cacheKey)
    {
        var target = WindowsTargetName(cacheKey);
        if (!CredReadW(target, CredTypeGeneric, 0, out var credPtr))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                return null;
            }

            throw new KeyringUnavailableException($"Windows Credential Manager read failed (Win32 error {error})");
        }

        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (cred.CredentialBlob == 0 || cred.CredentialBlobSize == 0)
            {
                return null;
            }

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, (int)cred.CredentialBlobSize);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private static void WriteWindows(string cacheKey, string registryName, string token)
    {
        var targetPtr = Marshal.StringToHGlobalUni(WindowsTargetName(cacheKey));
        var userPtr = Marshal.StringToHGlobalUni(registryName);
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var blobPtr = Marshal.AllocHGlobal(tokenBytes.Length);
        try
        {
            Marshal.Copy(tokenBytes, 0, blobPtr, tokenBytes.Length);
            var cred = new NativeCredential
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = targetPtr,
                Comment = 0,
                LastWrittenLow = 0,
                LastWrittenHigh = 0,
                CredentialBlobSize = (uint)tokenBytes.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                AttributeCount = 0,
                CredentialAttributes = 0,
                TargetAlias = 0,
                UserName = userPtr,
            };

            if (!CredWriteW(ref cred, 0))
            {
                var error = Marshal.GetLastWin32Error();
                throw new KeyringUnavailableException($"Windows Credential Manager write failed (Win32 error {error})");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(blobPtr);
            Marshal.FreeHGlobal(userPtr);
            Marshal.FreeHGlobal(targetPtr);
        }
    }

    private static bool DeleteWindows(string cacheKey)
    {
        if (CredDeleteW(WindowsTargetName(cacheKey), CredTypeGeneric, 0))
        {
            return true;
        }

        var error = Marshal.GetLastWin32Error();
        if (error == ErrorNotFound)
        {
            return false;
        }

        throw new KeyringUnavailableException($"Windows Credential Manager delete failed (Win32 error {error})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public nint TargetName;
        public nint Comment;
        public uint LastWrittenLow;
        public uint LastWrittenHigh;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint CredentialAttributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [LibraryImport(MacSecurityLibrary)]
    private static partial int SecKeychainAddGenericPassword(
        nint keychain,
        uint serviceNameLength,
        byte[] serviceName,
        uint accountNameLength,
        byte[] accountName,
        uint passwordLength,
        byte[] passwordData,
        out nint itemRef);

    [LibraryImport(MacSecurityLibrary)]
    private static partial int SecKeychainFindGenericPassword(
        nint keychainOrArray,
        uint serviceNameLength,
        byte[] serviceName,
        uint accountNameLength,
        byte[] accountName,
        out uint passwordLength,
        out nint passwordData,
        out nint itemRef);

    [LibraryImport(MacSecurityLibrary)]
    private static partial int SecKeychainItemDelete(nint itemRef);

    [LibraryImport(MacSecurityLibrary)]
    private static partial int SecKeychainItemFreeContent(nint attrList, nint data);

    [LibraryImport(MacCoreFoundationLibrary)]
    private static partial void CFRelease(nint cf);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWriteW(ref NativeCredential userCredential, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredReadW(string targetName, uint type, uint reservedFlag, out nint credentialPtr);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDeleteW(string targetName, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void CredFree(nint cred);
}
