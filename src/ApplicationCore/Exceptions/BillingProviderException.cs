using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The billing system refused the request itself; the caller can act on the message.</summary>
    Rejected,

    /// <summary>Our credentials or catalog settings are wrong; the caller cannot fix it.</summary>
    Misconfigured,

    /// <summary>The billing system is down, throttling us or answering nonsense. Nothing was changed.</summary>
    Unavailable,

    /// <summary>The billing system did not answer in time. Nothing was changed.</summary>
    TimedOut,

    /// <summary>A write was sent and its result is not known: it may have taken effect.</summary>
    OutcomeUnknown
}

/// <summary>A failed call to the billing system. <see cref="Exception.Message"/> is always safe to show to the caller.</summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
}
