using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    /// <summary>The requested plan is not offered.</summary>
    PlanNotFound,

    /// <summary>The plan needs a stored payment method, which this store does not collect.</summary>
    PaymentMethodRequired,

    /// <summary>The billing system understood the request and refused it; retrying unchanged will not help.</summary>
    Rejected,

    /// <summary>The billing system is unreachable, overloaded or misconfigured; the request may be retried.</summary>
    Unavailable
}

/// <summary>
/// A billing operation failed. <see cref="Exception.Message"/> is safe to show to the shopper;
/// provider details are only logged.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public BillingError Error { get; }
}
