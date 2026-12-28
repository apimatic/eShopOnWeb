using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Caller-safe failure raised by the subscription service; carries the HTTP status to answer with.</summary>
public class SubscriptionException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public SubscriptionException(HttpStatusCode statusCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
