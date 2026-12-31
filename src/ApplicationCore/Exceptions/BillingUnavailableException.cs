using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be used: unreachable, failing, or misconfigured.
/// The message is safe to show to callers; details belong in the inner exception and logs.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("Subscription billing is temporarily unavailable. Please try again later.", innerException)
    {
    }
}
