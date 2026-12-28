using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure already translated to a caller-safe HTTP status and message.</summary>
public class SubscriptionServiceException : Exception
{
    public SubscriptionServiceException(HttpStatusCode statusCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
