using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system is unreachable, failing or misconfigured. The message is safe to show to callers;
/// the cause is carried by the inner exception and the logs.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("Subscription billing is temporarily unavailable. Please try again later.", innerException)
    {
    }
}
