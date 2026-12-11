using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A subscription failure with the HTTP status the caller should see. Messages are caller-safe.
/// </summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
