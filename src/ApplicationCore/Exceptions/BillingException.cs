using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The caller sent something that cannot be accepted.</summary>
    InvalidRequest,
    /// <summary>The request was well formed, but the plan or the billing provider refused it.</summary>
    Rejected,
    /// <summary>The provider answered in a way this app cannot use, including refusing our credentials.</summary>
    ProviderError,
    /// <summary>The provider could not be reached in time or is throttling us.</summary>
    ProviderUnavailable
}

/// <summary>
/// The only exception billing code raises. <see cref="Exception.Message"/> is safe to show to the caller;
/// provider detail stays in <see cref="Exception.InnerException"/> and the logs.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null, bool outcomeUnknown = false)
        : base(message, innerException)
    {
        Failure = failure;
        OutcomeUnknown = outcomeUnknown;
    }

    public BillingFailure Failure { get; }

    /// <summary>True when a write failed in a way that leaves open whether the provider acted on it.</summary>
    public bool OutcomeUnknown { get; }
}
