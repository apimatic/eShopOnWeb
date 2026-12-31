using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached, or did not give a usable answer.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message,
        bool outcomeUnknown = false,
        TimeSpan? retryAfter = null,
        Exception? innerException = null) : base(message, innerException)
    {
        OutcomeUnknown = outcomeUnknown;
        RetryAfter = retryAfter;
    }

    /// <summary>
    /// True when a write may have been applied even though it was not confirmed, so it must be looked up
    /// rather than blindly repeated.
    /// </summary>
    public bool OutcomeUnknown { get; }

    public TimeSpan? RetryAfter { get; }
}
