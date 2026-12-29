using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A failure already translated to a caller-safe HTTP status and message.</summary>
public sealed class SubscriptionFailure : Exception
{
    public SubscriptionFailure(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
