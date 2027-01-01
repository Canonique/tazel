// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Google.Rpc;

namespace Canonique.Tazel.Reapi;

/// <summary>
/// How an executor names the blobs of an action that its store does not have: a <c>PreconditionFailure</c> with a violation
/// <c>MISSING</c> for each. A client that reads it uploads them and asks again.
/// </summary>
internal static class MissingBlobs
{
    /// <summary>The trailer in which gRPC carries the <c>google.rpc.Status</c> of a failed call.</summary>
    public const string Trailer = "grpc-status-details-bin";

    /// <summary>More than these are not read: who uploads asks for all that is missing anyway.</summary>
    public const int Most = 100;

    private const string Kind = "MISSING";
    private const string Root = "blobs/";
    private const int HashLength = 64;

    /// <summary>The detail that names the blobs, each by its SHA-256 and its size.</summary>
    public static Any Name(params IEnumerable<(string Hash, long Size)> blobs) => Any.Pack(new PreconditionFailure
    {
        Violations =
        {
            blobs.Select(blob => new PreconditionFailure.Types.Violation
            {
                Type = Kind, Subject = string.Create(CultureInfo.InvariantCulture, $"{Root}{blob.Hash}/{blob.Size}"),
            }),
        },
    });

    /// <summary>
    /// The blobs that <paramref name="status"/> names as missing. There are none when it has another code, or when it names
    /// anything else beside them, since uploading them would not help then.
    /// </summary>
    public static IReadOnlyList<(string Hash, long Size)> NamedIn(Status? status)
    {
        const int failedPrecondition = 9;
        var named = new List<(string, long)>();
        if (status?.Code != failedPrecondition)
        {
            return named;
        }

        try
        {
            foreach (var detail in status.Details)
            {
                if (!detail.TryUnpack<PreconditionFailure>(out var failure))
                {
                    continue;
                }

                foreach (var violation in failure.Violations)
                {
                    if (violation.Type != Kind || BlobOf(violation.Subject) is not { } blob)
                    {
                        return [];
                    }

                    named.Add(blob);
                    if (named.Count == Most)
                    {
                        return named;
                    }
                }
            }
        }
        catch (InvalidProtocolBufferException)
        {
            return [];
        }

        return named;
    }

    /// <summary>The same for the value of <see cref="Trailer"/>, which is null when there is none.</summary>
    public static IReadOnlyList<(string Hash, long Size)> NamedIn(byte[]? trailer)
    {
        try
        {
            return trailer is null ? [] : NamedIn(Status.Parser.ParseFrom(trailer));
        }
        catch (InvalidProtocolBufferException)
        {
            return [];
        }
    }

    // "blobs/<hash>/<size>", as Name writes it. Another digest function would stand between the two.
    private static (string Hash, long Size)? BlobOf(string subject)
    {
        var sizeAt = Root.Length + HashLength + 1;
        return subject.Length > sizeAt && subject.StartsWith(Root, StringComparison.Ordinal) && subject[sizeAt - 1] == '/' &&
            subject.Substring(Root.Length, HashLength) is var hash && hash.All(char.IsAsciiHexDigitLower) &&
            long.TryParse(subject.AsSpan(sizeAt), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                ? (hash, size)
                : null;
    }
}
