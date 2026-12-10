using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The application cannot carry out the request. <see cref="ExceptionMiddleware"/> turns it into
/// the HTTP status plus a reason.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, int? upstreamStatus = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        UpstreamStatus = upstreamStatus;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }

    /// <summary>The status Maxio answered with, when it answered.</summary>
    public int? UpstreamStatus { get; }

    /// <summary>True when a write may or may not have reached Maxio.</summary>
    public bool OutcomeUnknown { get; }
}
