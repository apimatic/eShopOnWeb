using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out; the middleware answers with <see cref="StatusCode"/> and the message.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// The write may or may not have reached Maxio (connection failure, timeout, or an unreadable 2xx body).
/// Call sites catch this to settle the outcome by re-reading Maxio state.
/// </summary>
public class BillingOutcomeUnknownException : BillingException
{
    public BillingOutcomeUnknownException(string message, Exception? inner = null) : base(502, message, inner)
    {
    }
}
