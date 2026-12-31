using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The billing system could not be used, or gave an unusable answer.</summary>
    Unavailable,

    /// <summary>The billing system is refusing requests for now.</summary>
    Busy,

    /// <summary>The billing system refused this particular request.</summary>
    Rejected,

    /// <summary>A write was sent, and whether it took effect is not known yet.</summary>
    OutcomeUnknown
}

/// <summary>
/// A failure of the billing system. The message is safe to show to the caller; technical detail is
/// carried by the inner exception only.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }

    public static BillingException Unavailable(Exception? innerException = null) =>
        new(BillingFailure.Unavailable, "The billing service is currently unavailable.", innerException);
}
