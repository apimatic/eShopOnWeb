using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be used, or did not say what became of a request.
/// The message is safe to show to callers; the cause is in the logs and inner exception.
/// </summary>
public class BillingUnavailableException : Exception
{
    /// <summary>True when trying again later may help; false when the integration itself needs fixing.</summary>
    public bool IsTransient { get; }

    public BillingUnavailableException(bool isTransient, Exception? innerException = null)
        : base(isTransient
            ? "The billing system is temporarily unavailable. Please try again shortly."
            : "Subscription billing is not available because of a configuration problem.", innerException)
    {
        IsTransient = isTransient;
    }
}
