using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Caller-safe failure of a subscription operation, carrying the HTTP status the caller should see.</summary>
public class SubscriptionException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public SubscriptionException(HttpStatusCode statusCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Internal: the provider answered a write with a typed rejection.</summary>
internal sealed class ProviderRejectionException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string? Detail { get; }

    public ProviderRejectionException(HttpStatusCode statusCode, string? detail, Exception inner)
        : base("The billing provider rejected the request.", inner)
    {
        StatusCode = statusCode;
        Detail = detail;
    }
}
