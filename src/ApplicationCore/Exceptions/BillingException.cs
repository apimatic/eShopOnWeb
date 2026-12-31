using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A billing operation failed. <see cref="Exception.Message"/> is always safe to show to the caller;
/// provider details are only in the logs and the inner exception.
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

public enum BillingError
{
    /// <summary>The requested plan is not one this shop offers.</summary>
    PlanNotFound,

    /// <summary>The plan or the billing provider does not allow this subscription.</summary>
    Rejected,

    /// <summary>The same subscription is being created by another request.</summary>
    InProgress,

    /// <summary>The provider may or may not have acted; it will be settled on a later request.</summary>
    OutcomeUnknown,

    /// <summary>The provider is temporarily unable to serve us (unreachable, timed out, throttled).</summary>
    Unavailable,

    /// <summary>Our credentials, configuration or integration is at fault.</summary>
    ProviderFailure
}
