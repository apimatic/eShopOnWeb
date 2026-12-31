using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    InvalidRequest,
    PlanNotFound,
    PaymentMethodRequired,
    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,
    /// <summary>The billing system could not be reached or failed; the outcome of a write is unknown.</summary>
    Unavailable,
    NotConfigured
}

public class BillingException : Exception
{
    public BillingException(BillingError error, string message, IReadOnlyList<string>? details = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
        Details = details ?? Array.Empty<string>();
    }

    public BillingError Error { get; }

    /// <summary>Validation messages returned by the billing system.</summary>
    public IReadOnlyList<string> Details { get; }
}
