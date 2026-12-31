using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached or did not answer usefully. The outcome of a write is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
