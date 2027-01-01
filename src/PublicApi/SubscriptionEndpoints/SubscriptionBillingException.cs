using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A failure already translated to a caller-safe HTTP status and message.</summary>
public class SubscriptionBillingException : Exception
{
    public int StatusCode { get; }
    public int? RetryAfterSeconds { get; init; }

    public SubscriptionBillingException(int statusCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
