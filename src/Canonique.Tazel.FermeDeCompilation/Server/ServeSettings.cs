// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Canonique.Tazel.FermeDeCompilation.Scheduling;

namespace Canonique.Tazel.FermeDeCompilation.Server;

/// <summary>A setting of a Ferme that cannot be; the message is for the person who wrote it.</summary>
internal sealed class SettingException : Exception
{
    /// <summary>What is wrong.</summary>
    public SettingException(string message)
        : base(message)
    {
    }

    /// <summary>What is wrong, and why.</summary>
    public SettingException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>Nothing to say.</summary>
    public SettingException()
    {
    }
}

/// <summary>Everything <c>tazel ferme serve</c> needs, from the settings as they are written.</summary>
internal sealed record ServeSettings(FermeSettings Ferme, IReadOnlyList<Uri> Listeners, string? Certificate, string? CertificateKey)
{
    private const long DefaultMaxBytes = 10L << 30;
    private static readonly string[] Schemes = ["grpcs", "grpc", "grpc+unix"];

    /// <summary>The primary listen address (first entry of <see cref="Listeners"/>).</summary>
    public Uri Listen => Listeners[0];

    /// <summary>Reads the settings; those not given have their defaults.</summary>
    /// <exception cref="SettingException">One is missing or wrong, or two do not go together.</exception>
    public static ServeSettings From(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var rawListen = values.GetValueOrDefault("listen") ?? throw new SettingException(
            "a Ferme needs an address to listen at: listen, such as grpcs://0.0.0.0:8980 or grpc+unix:///run/ferme.sock");
        var listeners = rawListen
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Address)
            .ToList();
        if (listeners.Count == 0)
        {
            throw new SettingException(
                "a Ferme needs an address to listen at: listen, such as grpcs://0.0.0.0:8980 or grpc+unix:///run/ferme.sock");
        }

        var anonymous = values.GetValueOrDefault("anonymous", "none") switch
        {
            "none" => Scopes.None,
            // Never execute: whoever may have actions run is somebody the owner of the Ferme knows.
            var text => TokenFile.ParseCacheScopes(text) ?? throw new SettingException($"anonymous: '{text}' is not none, cache-read, or cache-read,cache-write"),
        };
        var hasGrpcs = listeners.Exists(uri => uri.Scheme == "grpcs");
        var (certificate, key) = (values.GetValueOrDefault("certificate"), values.GetValueOrDefault("certificate-key"));
        if (hasGrpcs ? certificate is null || key is null : certificate is not null || key is not null)
        {
            throw new SettingException("certificate and certificate-key, two PEM files, belong to an address with grpcs://, which needs both");
        }

        if (listeners.FirstOrDefault(uri => uri.Scheme == "grpc") is { } plainGrpc && anonymous == Scopes.None)
        {
            throw new SettingException(
                $"{plainGrpc} has no TLS, so clients send it no token, and nobody could do anything: use grpcs://, or on a network you trust " +
                "say with anonymous what everybody there may do");
        }

        var most = values.TryGetValue("max-size", out var size) ? Size("max-size", size) : DefaultMaxBytes;
        var blob = values.TryGetValue("max-blob-size", out var blobSize) ? Size("max-blob-size", blobSize) : Math.Min(most, StoreLimits.DefaultMaxBlobBytes);
        if (blob > most)
        {
            throw new SettingException("max-blob-size is larger than max-size, so such a blob would never fit");
        }

        var instance = values.GetValueOrDefault("instance", "");
        if (instance.Length > 0 && !instance.Split('/').All(IsInstancePart))
        {
            throw new SettingException($"instance: '{instance}' is not words of letters, digits, '.', '_' and '-' with '/' between them");
        }

        var execution = values.GetValueOrDefault("execution", "false") switch
        {
            "true" => new SchedulerSettings(),
            "false" => null,
            var text => throw new SettingException($"execution: '{text}' is not true or false"),
        };
        if (execution is not null && listeners.FirstOrDefault(uri => uri.Scheme == "grpc") is { } insecureExec)
        {
            throw new SettingException($"{insecureExec} has no TLS, so clients and workers send it no token, and execution takes one from each: use grpcs://");
        }

        return new ServeSettings(
            new FermeSettings
            {
                Directory = DirectoryOf(values), Limits = new StoreLimits(most, blob), Instance = instance, Anonymous = anonymous, Execution = execution,
            },
            listeners, certificate, key);
    }

    /// <summary>The directory of the store and the tokens.</summary>
    public static string DirectoryOf(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return values.TryGetValue("directory", out var directory) && Path.IsPathFullyQualified(directory)
            ? directory
            : throw new SettingException("directory has to be a full path");
    }

    /// <summary>Reads the certificate and the key of a <c>grpcs://</c> address, with the certificates between it and the root.</summary>
    public (X509Certificate2 Certificate, X509Certificate2Collection Chain)? LoadCertificate()
    {
        if (Certificate is null)
        {
            return null;
        }

        try
        {
            var chain = new X509Certificate2Collection();
            chain.ImportFromPemFile(Certificate);
            var certificate = X509Certificate2.CreateFromPemFile(Certificate, CertificateKey);
            if (OperatingSystem.IsWindows())
            {
                // TLS on Windows does not take a key that lives in memory only.
                using var pem = certificate;
                certificate = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
            }

            return (certificate, chain);
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException or FormatException or InvalidOperationException or
            NotSupportedException or IOException or UnauthorizedAccessException)
        {
            throw new SettingException($"the certificate {Certificate} with the key {CertificateKey} cannot be used: {error.Message}", error);
        }
    }

    // What an instance name cannot have: the words the names of ByteStream begin with.
    private static bool IsInstancePart(string part) =>
        part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') &&
        part is not ("blobs" or "uploads" or "compressed-blobs" or "actions" or "actionResults" or "operations" or "capabilities");

    private static Uri Address(string text)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out var address) && Schemes.Contains(address.Scheme, StringComparer.Ordinal) &&
            address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
        {
            var valid = address.Scheme == "grpc+unix"
                ? address.Host.Length == 0 && address.AbsolutePath.Length > 1
                : address.AbsolutePath is "/" or "" && address.Port >= 0 && (address.Host == "localhost" || IPAddress.TryParse(address.DnsSafeHost, out _));
            if (valid)
            {
                return address;
            }
        }

        throw new SettingException(
            $"listen: '{text}' is not grpcs://<IP address>:<port>, grpc://<IP address>:<port> or grpc+unix:///<path>; 0.0.0.0 and [::] are every address");
    }

    private static long Size(string name, string text)
    {
        if (text.Length == 0)
        {
            throw new SettingException($"{name}: '{text}' is not a size, such as 500M, 20G or 1T");
        }

        var (digits, factor) = char.ToUpperInvariant(text[^1]) switch
        {
            'B' => (text[..^1], 1L),
            'K' => (text[..^1], 1L << 10),
            'M' => (text[..^1], 1L << 20),
            'G' => (text[..^1], 1L << 30),
            'T' => (text[..^1], 1L << 40),
            >= '0' and <= '9' => (text, 1L << 20),
            _ => ("", 0L),
        };
        return factor > 0 && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number > 0 && number <= long.MaxValue / 2 / factor
                ? number * factor
                : throw new SettingException($"{name}: '{text}' is not a size, such as 500M, 20G or 1T");
    }
}
