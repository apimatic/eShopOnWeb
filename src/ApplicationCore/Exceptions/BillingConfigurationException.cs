using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing integration is set up incorrectly, e.g. missing settings or refused credentials. The message is meant
/// for operators, not for shoppers.
/// </summary>
public class BillingConfigurationException : Exception
{
    public BillingConfigurationException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
