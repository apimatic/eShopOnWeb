namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Billing settings are missing or do not match the billing site. Needs an operator, not a retry.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}
