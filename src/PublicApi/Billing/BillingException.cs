using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A billing failure that is safe to show to the API caller: <see cref="Exception.Message"/> never carries
/// SDK type names, URLs or credentials.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? innerException = null, bool outcomeUnknown = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>HTTP status to answer the caller with.</summary>
    public int StatusCode { get; }

    /// <summary>True when a write may have been applied by the billing provider although the call failed.</summary>
    public bool OutcomeUnknown { get; }
}
