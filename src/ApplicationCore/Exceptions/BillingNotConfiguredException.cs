using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when the subscription billing integration is invoked but required
/// configuration (e.g. the Maxio API key, site subdomain or product family
/// handle) is missing.
/// </summary>
public class BillingNotConfiguredException : Exception
{
    public BillingNotConfiguredException(string message) : base(message)
    {
    }
}