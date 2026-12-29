using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A caller-safe failure of the subscription capability; <see cref="StatusCode"/> is what the API answers with.</summary>
public sealed class SubscriptionException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public SubscriptionException(HttpStatusCode statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
