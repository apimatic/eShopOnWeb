using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>Billing settings are missing or invalid in this deployment.</summary>
    NotConfigured,

    /// <summary>The billing system refused the request, e.g. a validation error.</summary>
    Rejected,

    /// <summary>The billing system could not be reached, timed out or is throttling.</summary>
    Unavailable,

    /// <summary>The billing system answered in a way this application cannot handle.</summary>
    Unexpected
}

/// <summary>A failure talking to the billing system. The message is safe to show to API callers.</summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
}
