using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a request. <see cref="ExceptionMiddleware"/> answers with <see cref="StatusCode"/>
/// and the message as the reason.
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
/// The connection to Maxio failed (or timed out) on a call: a write may still have landed.
/// </summary>
public class MaxioUnknownOutcomeException : BillingException
{
    public MaxioUnknownOutcomeException(string message, Exception inner) : base(502, message, inner)
    {
    }
}
