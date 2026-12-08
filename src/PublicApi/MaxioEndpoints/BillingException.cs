using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// The application cannot carry out the request. Carries the HTTP status and the reason given to the caller.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// A write to Maxio ended without an answer (connection failure or timeout): Maxio may have acted.
/// </summary>
public class MaxioUnknownOutcomeException : Exception
{
    public MaxioUnknownOutcomeException(string message, Exception inner) : base(message, inner) { }
}
