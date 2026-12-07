using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A billing request the application cannot carry out. Carries the 4xx/5xx status and the reason that
/// <see cref="Middleware.ExceptionMiddleware"/> writes to the caller.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// A write whose connection failed after Maxio may have acted. Settled by re-reading, never reported as a failure.
/// </summary>
public sealed class UnknownOutcomeException : BillingException
{
    public UnknownOutcomeException(int statusCode, string message, Exception inner) : base(statusCode, message, inner)
    {
    }
}
