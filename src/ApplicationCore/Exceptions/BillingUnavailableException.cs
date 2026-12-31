using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached, timed out, throttled the request, or failed.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }

    /// <summary>True when a write may or may not have been applied, so it must be read back.</summary>
    public bool OutcomeUnknown { get; init; }

    public bool IsTimeout { get; init; }

    public bool IsThrottled { get; init; }

    public TimeSpan? RetryAfter { get; init; }
}
