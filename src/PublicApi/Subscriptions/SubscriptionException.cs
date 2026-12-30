using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A failure of the subscription capability, already shaped for the HTTP caller (status + safe message).</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
