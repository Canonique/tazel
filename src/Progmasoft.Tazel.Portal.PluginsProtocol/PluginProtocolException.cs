// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Net;

namespace Progmasoft.Tazel.Portal.PluginsProtocol;

/// <summary>
/// A protocol, validation, integrity, or transport failure when talking to a Tazel Portal Plugins repository or API.
/// </summary>
public sealed class PluginProtocolException : Exception
{
    /// <summary>Creates an empty protocol exception.</summary>
    public PluginProtocolException()
    {
    }

    /// <summary>Creates a protocol exception with an explanation.</summary>
    /// <param name="message">Why the operation failed.</param>
    public PluginProtocolException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a protocol exception with an explanation and underlying cause.</summary>
    /// <param name="message">Why the operation failed.</param>
    /// <param name="innerException">The underlying exception.</param>
    public PluginProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates a protocol exception carrying an HTTP status code returned by the server.</summary>
    /// <param name="message">Why the operation failed.</param>
    /// <param name="statusCode">The HTTP status code returned by the server.</param>
    public PluginProtocolException(string message, HttpStatusCode statusCode)
        : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>The HTTP status code returned by the server, when the failure came from an HTTP response.</summary>
    public HttpStatusCode? StatusCode { get; }
}
