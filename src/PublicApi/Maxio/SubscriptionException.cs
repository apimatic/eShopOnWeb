using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A subscription operation failed; carries a caller-safe message and the HTTP status to present.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int statusCode, string message, HttpStatusCode? providerStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ProviderStatus = providerStatus;
    }

    /// <summary>Status to present to our caller.</summary>
    public int StatusCode { get; }

    /// <summary>Status the billing provider answered with, when it answered.</summary>
    public HttpStatusCode? ProviderStatus { get; }
}
