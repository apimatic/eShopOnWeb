using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// A billing failure translated for the API caller. <see cref="Exception.Message"/> is always safe to return.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? innerException = null, bool outcomeUnknown = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>The HTTP status to answer the API caller with.</summary>
    public int StatusCode { get; }

    /// <summary>True when a write was sent but it is not known whether the provider applied it.</summary>
    public bool OutcomeUnknown { get; }
}
