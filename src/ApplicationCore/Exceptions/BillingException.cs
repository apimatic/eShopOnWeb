using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    /// <summary>The application has no usable billing configuration.</summary>
    NotConfigured,
    PlanNotFound,
    PaymentMethodRequired,
    /// <summary>The billing system refused the request as invalid.</summary>
    Rejected,
    /// <summary>The reference of a new record is already taken by another one.</summary>
    ReferenceTaken,
    /// <summary>An identical request is still being processed.</summary>
    InProgress,
    /// <summary>The billing system is unreachable, overloaded or failing; trying again later may succeed.</summary>
    Unavailable,
    /// <summary>The billing system answered in a way that needs an operator, e.g. refused credentials.</summary>
    Misconfigured
}

/// <summary>
/// A billing operation failed. The message is safe to show to API callers.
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
