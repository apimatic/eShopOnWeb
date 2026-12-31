using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached, is not configured, or answered unexpectedly.
/// The message is safe to show to callers; the cause is in <see cref="Exception.InnerException"/>.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(Exception innerException)
        : base("Subscription billing is temporarily unavailable. Please try again shortly.", innerException)
    {
    }
}
