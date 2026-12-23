using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The provider is unreachable, overloaded or failing. Nothing was changed.</summary>
    Unavailable,
    /// <summary>Our credentials or catalog settings are wrong. The shopper cannot fix this.</summary>
    Misconfigured,
    /// <summary>The provider understood the request and refused it.</summary>
    Rejected,
    /// <summary>A write was sent and may or may not have taken effect.</summary>
    OutcomeUnknown
}

/// <summary>
/// The only failure type billing calls surface. <see cref="Exception.Message"/> is always safe to show to a caller.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingFailure Failure { get; }

    public BillingProviderException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }
}
