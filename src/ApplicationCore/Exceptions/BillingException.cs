using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    /// <summary>The requested plan is not on offer.</summary>
    UnknownPlan,

    /// <summary>The billing system refused the request as invalid.</summary>
    Rejected,

    /// <summary>An identical request is still being processed.</summary>
    InProgress,

    /// <summary>The billing system could not be reached, is overloaded or did not answer.</summary>
    Unavailable,

    /// <summary>The billing system answered in a way that could not be acted on.</summary>
    ProviderFailure,

    /// <summary>This application's billing credentials or settings are wrong.</summary>
    Misconfigured
}

/// <summary>
/// The only failure type that leaves the billing integration. Its message is safe to show to callers.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingError error, string message, Exception? innerException = null,
        bool outcomeUnknown = false) : base(message, innerException)
    {
        Error = error;
        OutcomeUnknown = outcomeUnknown;
    }

    public BillingError Error { get; }

    /// <summary>True when a write may have taken effect even though it was reported as failed.</summary>
    public bool OutcomeUnknown { get; }
}
