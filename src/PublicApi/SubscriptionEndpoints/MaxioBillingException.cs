using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The single failure type raised by <see cref="MaxioSubscriptionService"/>: every Maxio
/// SDK exception is translated into this at the service boundary, carrying a caller-safe
/// message and the caller-facing HTTP status. SDK/framework exception details stay in the
/// logs via <see cref="InnerException"/> and never reach the wire.
/// </summary>
public class MaxioBillingException : Exception
{
    /// <summary>
    /// Caller-facing HTTP status: the provider's 4xx when it rejected the caller's request
    /// (400/404/409/422), 502 when our credentials or the provider failed, 503 when the
    /// provider is unreachable or an outcome is still unknown.
    /// </summary>
    public int StatusCode { get; }

    /// <summary>Provider-supplied error messages, when the error body carried any.</summary>
    public IReadOnlyList<string>? Errors { get; }

    public MaxioBillingException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
    }
}