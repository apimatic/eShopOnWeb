using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio integration is missing required configuration
/// (Maxio:ApiKey, Maxio:Subdomain or Maxio:BaseUrl, Maxio:ProductFamilyHandle).
/// The message is written to be actionable for whoever is running the app.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}