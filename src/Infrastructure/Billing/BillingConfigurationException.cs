using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Thrown when the Maxio integration is missing required configuration
/// (e.g. <c>Maxio:ApiKey</c>, <c>Maxio:Subdomain</c> or <c>Maxio:ProductFamilyHandle</c>).
/// </summary>
public class BillingConfigurationException : Exception
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}