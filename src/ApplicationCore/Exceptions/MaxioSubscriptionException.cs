using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Raised by the subscription-billing service when a Maxio call fails or the request cannot
/// be fulfilled. <see cref="StatusCode"/> carries the HTTP status the API boundary should map
/// the failure onto (the provider's own status where it rejected the caller, 502 where the
/// provider itself or the transport failed, 409 where a duplicate request is in progress).
/// The message is caller-safe: it never contains credentials or raw SDK internals.
/// </summary>
public class MaxioSubscriptionException : Exception
{
    public MaxioSubscriptionException(string message) : base(message)
    {
    }

    public MaxioSubscriptionException(string message, int statusCode) : base(message)
    {
        StatusCode = statusCode;
    }

    public MaxioSubscriptionException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public MaxioSubscriptionException(string message, int statusCode, Exception innerException) : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    /// <summary>The HTTP status the caller should receive, when one applies.</summary>
    public int? StatusCode { get; }
}