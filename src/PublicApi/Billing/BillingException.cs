using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out. Carries the HTTP status and the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>The connection failed after Maxio may have acted on a write.</summary>
public class OutcomeUnknownException : BillingException
{
    public OutcomeUnknownException(Exception inner)
        : base(503, "Maxio did not answer; the outcome of the request is unknown.", inner)
    {
    }
}
