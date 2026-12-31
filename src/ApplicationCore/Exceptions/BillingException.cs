using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base type for failures reported by the billing system. Messages are safe to show to shoppers; provider detail is logged
/// where the failure is detected.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The billing system understood the request and declined it. Repeating it unchanged will not help.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException()
        : base("The billing system declined the request.")
    {
    }
}

/// <summary>
/// The billing system could not be used. For a write, the outcome is unknown: it may have been applied.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("Subscription billing is temporarily unavailable. Please try again later.", innerException)
    {
    }
}
