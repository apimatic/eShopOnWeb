using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>Billing settings are missing.</summary>
    NotConfigured,
    /// <summary>The billing system rejected our credentials or does not know the configured resources.</summary>
    Misconfigured,
    /// <summary>The billing system refused the request as invalid.</summary>
    Rejected,
    /// <summary>The billing system could not be reached or failed; the request may be retried.</summary>
    Unavailable
}

public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message,
        IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingFailure Failure { get; }

    /// <summary>Validation messages returned by the billing system.</summary>
    public IReadOnlyList<string> Errors { get; }
}
