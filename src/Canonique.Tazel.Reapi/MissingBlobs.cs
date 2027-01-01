// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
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

    private const string Kind = "MISSING";

    /// <summary>The detail that names the blob with the SHA-256 <paramref name="hash"/>.</summary>
    public static Any Name(string hash, long size) => Any.Pack(new PreconditionFailure
    {
        Violations = { new PreconditionFailure.Types.Violation { Type = Kind, Subject = $"blobs/{hash}/{size}" } },
    });

    /// <summary>Whether <paramref name="details"/> say that blobs are missing, and nothing else that uploading them would not help.</summary>
    public static bool AreNamedIn(IEnumerable<Any> details)
    {
        var any = false;
        foreach (var detail in details)
        {
            if (!detail.TryUnpack<PreconditionFailure>(out var failure))
            {
                continue;
            }

            foreach (var violation in failure.Violations)
            {
                if (violation.Type != Kind)
                {
                    return false;
                }

                any = true;
            }
        }

        return any;
    }

    /// <summary>The same for the value of <see cref="Trailer"/>, which is null when there is none.</summary>
    public static bool AreNamedIn(byte[]? trailer)
    {
        try
        {
            return trailer is not null && AreNamedIn(Status.Parser.ParseFrom(trailer).Details);
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
    }
}
