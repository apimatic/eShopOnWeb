using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider could not be used; nothing was created.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(Exception? innerException = null)
        : base("Billing is temporarily unavailable. Please try again later.", innerException)
    {
    }
}
