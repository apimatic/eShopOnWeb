using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a request. Mapped by <see cref="Middleware.ExceptionMiddleware"/> to its
/// status and a JSON ErrorDetails body holding the reason.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string reason, bool outcomeUnknown = false, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }

    /// <summary>True when a write may have been applied by the billing system although the call failed.</summary>
    public bool OutcomeUnknown { get; }
}
