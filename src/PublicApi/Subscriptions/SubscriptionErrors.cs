using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// A provider failure already translated into a caller-safe message and an HTTP status.
/// 4xx from the provider that describes the caller's request is preserved; provider
/// configuration, rate-limit and transport failures become 5xx.
/// </summary>
public sealed class BillingProviderException : Exception
{
    public int StatusCode { get; }

    public BillingProviderException(string message, int statusCode, Exception innerException)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Another request already owns this user's subscribe claim.</summary>
public sealed class SubscriptionInProgressException : Exception
{
    public SubscriptionInProgressException(string message) : base(message) { }
}
