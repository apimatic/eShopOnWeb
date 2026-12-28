using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A failure already translated to an HTTP status and a caller-safe message.</summary>
public class SubscriptionException : Exception
{
    public int HttpStatus { get; }
    public int? RetryAfterSeconds { get; init; }

    public SubscriptionException(int httpStatus, string message, Exception? inner = null) : base(message, inner)
    {
        HttpStatus = httpStatus;
    }
}
