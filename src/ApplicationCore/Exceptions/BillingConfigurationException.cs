using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing settings are missing or wrong. Only an operator can fix this.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
