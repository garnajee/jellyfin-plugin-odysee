using System;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>Kind of an Odysee call failure (ADR-001 §5).</summary>
public enum OdyseeApiErrorKind
{
    /// <summary>Unspecified (prototype code).</summary>
    Unknown = 0,

    /// <summary>Transport error (connection, DNS, TLS).</summary>
    Transport,

    /// <summary>Timed out.</summary>
    Timeout,

    /// <summary>Unexpected HTTP status (see <see cref="OdyseeApiException.StatusCode"/>).</summary>
    Http,

    /// <summary>JSON-RPC error (see <see cref="OdyseeApiException.RpcCode"/>).</summary>
    JsonRpc,

    /// <summary>Unreadable response.</summary>
    Parse,

    /// <summary>Rate limit (429).</summary>
    RateLimited,

    /// <summary>Circuit breaker open: call not attempted.</summary>
    CircuitOpen,

    /// <summary>Signed redirect refused (scheme, port, host or shape outside the rules of ADR-003 §3c).</summary>
    UntrustedRedirect,
}

/// <summary>
/// Odysee call failure. The message never contains a full URL, a token or a raw response body
/// (ADR-001 §5): callers build it from symbolic labels.
/// </summary>
public sealed class OdyseeApiException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="OdyseeApiException"/> class.</summary>
    public OdyseeApiException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OdyseeApiException"/> class.</summary>
    /// <param name="message">Message.</param>
    public OdyseeApiException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OdyseeApiException"/> class.</summary>
    /// <param name="message">Message.</param>
    /// <param name="innerException">Cause.</param>
    public OdyseeApiException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OdyseeApiException"/> class.</summary>
    /// <param name="kind">Kind.</param>
    /// <param name="message">Message without private data.</param>
    /// <param name="innerException">Optional cause.</param>
    public OdyseeApiException(OdyseeApiErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    /// <summary>Gets the kind of failure.</summary>
    public OdyseeApiErrorKind Kind { get; init; }

    /// <summary>Gets the HTTP status (if <see cref="OdyseeApiErrorKind.Http"/> or <see cref="OdyseeApiErrorKind.RateLimited"/>).</summary>
    public int? StatusCode { get; init; }

    /// <summary>Gets the JSON-RPC code (if <see cref="OdyseeApiErrorKind.JsonRpc"/>).</summary>
    public int? RpcCode { get; init; }

    /// <summary>Gets a value indicating whether the failure is transient (a single retry is then allowed, ADR-001 §5).</summary>
    public bool IsTransient { get; init; }

    /// <summary>Gets the delay requested by Odysee before another attempt (429).</summary>
    public TimeSpan? RetryAfter { get; init; }
}
