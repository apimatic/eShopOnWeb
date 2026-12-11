using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Caller-safe failure from the subscription integration; carries the HTTP status to present.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public HttpStatusCode Status { get; }
}
