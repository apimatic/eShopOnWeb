using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A request the app cannot carry out, with the HTTP status to answer and a caller-safe reason.
/// Translated to a response by <see cref="Middleware.ExceptionMiddleware"/>.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
