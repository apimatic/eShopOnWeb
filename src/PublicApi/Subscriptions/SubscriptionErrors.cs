using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Caller-safe failure from the subscription/Maxio boundary. Provider exception messages,
/// request bodies and exception type names are never carried to the HTTP response.
/// </summary>
public sealed class MaxioServiceException : Exception
{
    public MaxioServiceException(
        string message,
        HttpStatusCode? statusCode = null,
        bool isAmbiguous = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        IsAmbiguous = isAmbiguous;
    }

    public HttpStatusCode? StatusCode { get; }

    /// <summary>
    /// True when the provider may have applied a write even though the outcome could not be read.
    /// </summary>
    public bool IsAmbiguous { get; }
}

/// <summary>
/// A claim for this caller operation already exists and has not been settled yet.
/// </summary>
public sealed class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}
