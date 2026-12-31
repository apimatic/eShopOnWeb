using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached, is misconfigured, or gave an unusable answer.
/// The message is safe to show to shoppers; diagnostics belong in the log.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("The billing service is currently unavailable. Please try again later.", innerException)
    {
    }
}
