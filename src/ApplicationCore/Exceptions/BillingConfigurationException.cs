using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing integration is missing settings or the billing system refuses them. Needs an operator.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
