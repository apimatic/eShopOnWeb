using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A failure already translated into a caller-safe status and message.</summary>
public sealed class SubscriptionFailure : Exception
{
    public int Status { get; }
    public int? RetryAfterSeconds { get; }

    public SubscriptionFailure(int status, string message, Exception? inner = null, int? retryAfterSeconds = null)
        : base(message, inner)
    {
        Status = status;
        RetryAfterSeconds = retryAfterSeconds;
    }
}
