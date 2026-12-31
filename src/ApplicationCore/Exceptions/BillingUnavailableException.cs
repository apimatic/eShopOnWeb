using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system is unreachable, failing or misconfigured. The message is deliberately generic because
/// it reaches the caller; the cause is logged where it is detected.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("Subscription billing is temporarily unavailable. Please try again later.", innerException)
    {
    }
}
