// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Net;

namespace Canonique.Tazel.Portal.RegistryProtocol;

/// <summary>
/// A protocol, validation, integrity, or transport failure when talking to a Tazel registry or Portal API.
/// </summary>
public sealed class RegistryProtocolException : Exception
{
    /// <summary>Creates an empty protocol exception.</summary>
    public RegistryProtocolException()
    {
    }

    /// <summary>Creates a protocol exception with an explanation.</summary>
    /// <param name="message">Why the operation failed.</param>
    public RegistryProtocolException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a protocol exception with an explanation and underlying cause.</summary>
    /// <param name="message">Why the operation failed.</param>
    /// <param name="innerException">The underlying exception.</param>
    public RegistryProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates a protocol exception carrying an HTTP status code returned by the server.</summary>
    /// <param name="message">Why the operation failed.</param>
    /// <param name="statusCode">The HTTP status code returned by the server.</param>
    public RegistryProtocolException(string message, HttpStatusCode statusCode)
        : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>The HTTP status code returned by the server, when the failure came from an HTTP response.</summary>
    public HttpStatusCode? StatusCode { get; }
}
