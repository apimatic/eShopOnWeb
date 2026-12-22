using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Thrown when the Maxio integration is not properly configured (missing API key,
/// base address or product family handle). Maps to HTTP 500 — it is a server-side
/// configuration problem, not a caller error.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when a call to the Maxio Advanced Billing API fails.
/// </summary>
public class MaxioBillingException : Exception
{
    public MaxioBillingException(string message, int? statusCode = null, IReadOnlyList<string>? errors = null, bool isTimeout = false)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
        IsTimeout = isTimeout;
    }

    public MaxioBillingException(string message, Exception innerException, int? statusCode = null, bool isTimeout = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = Array.Empty<string>();
        IsTimeout = isTimeout;
    }

    /// <summary>
    /// The HTTP status code returned by Maxio, or null when the failure happened at
    /// transport level (no HTTP response was received).
    /// </summary>
    public int? StatusCode { get; }

    /// <summary>
    /// Error messages parsed from the Maxio error response body (its "errors" array),
    /// when available.
    /// </summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>True when the request to Maxio timed out.</summary>
    public bool IsTimeout { get; }
}