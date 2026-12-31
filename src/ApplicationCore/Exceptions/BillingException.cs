using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    /// <summary>The requested plan is not part of the configured catalog.</summary>
    PlanNotFound,
    /// <summary>The plan needs a stored payment method, which this application does not capture.</summary>
    PaymentMethodRequired,
    /// <summary>The billing system refused the request as invalid.</summary>
    Rejected,
    /// <summary>A record with the same unique reference already exists, or is being created.</summary>
    Conflict,
    /// <summary>The billing system timed out, throttled us or failed. The outcome of a write is unknown.</summary>
    Unavailable,
    /// <summary>Billing settings are missing or wrong.</summary>
    NotConfigured,
    /// <summary>The billing system answered in a way we do not understand.</summary>
    UnexpectedResponse
}

/// <summary>
/// A billing failure. Messages are safe to show to API callers.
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
