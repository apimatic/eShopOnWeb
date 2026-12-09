using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A subscription-billing request the application cannot carry out. Carries the HTTP status
/// to answer with and the reason shown to the caller.
/// </summary>
public class MaxioOperationException : Exception
{
    public int StatusCode { get; }

    public MaxioOperationException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}
