using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached or did not give a usable answer. For a write request the outcome
/// is unknown: it may or may not have been applied.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}
