using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;

/// <summary>Represents a failed Maxio API call without exposing credentials.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
}
