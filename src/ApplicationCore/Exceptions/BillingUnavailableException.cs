using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider could not serve the request (outage, throttling, misconfiguration).
/// The message is safe to show to shoppers; details belong in the inner exception and the logs.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("Subscription billing is temporarily unavailable. Please try again later.", innerException)
    {
    }
}
