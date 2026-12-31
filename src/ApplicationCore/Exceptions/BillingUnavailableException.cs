using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached or is not usable (outage, throttling, timeout, bad configuration).
/// For writes the outcome is unknown: the request may still have been carried out.
/// The message is for logs, not for end users.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
