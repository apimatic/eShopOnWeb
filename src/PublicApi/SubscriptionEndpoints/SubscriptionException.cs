using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Caller-safe failure of a subscription operation. <see cref="StatusCode"/> is the HTTP status
/// the own API answers with.
/// </summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public int? RetryAfterSeconds { get; init; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
