namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Billing settings are missing or wrong. An operator has to fix this; retrying will not help.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}
