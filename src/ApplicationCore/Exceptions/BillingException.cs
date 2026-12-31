using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    /// <summary>Required billing settings are missing.</summary>
    NotConfigured,

    /// <summary>The billing system could not be reached or is temporarily failing. Safe to retry.</summary>
    Unavailable,

    /// <summary>The billing system refused our request for a reason the shopper cannot fix, e.g. bad credentials.</summary>
    Misconfigured,

    /// <summary>The billing system validated the request and rejected it.</summary>
    Rejected,

    /// <summary>The requested plan is not part of the catalog.</summary>
    PlanNotFound,

    /// <summary>The plan cannot be subscribed to without a payment method, which is not collected.</summary>
    PaymentMethodRequired,

    /// <summary>A competing request for the same subscription is still being processed.</summary>
    Conflict
}

/// <summary>
/// A failed billing operation. The message is safe to show to API callers.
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
