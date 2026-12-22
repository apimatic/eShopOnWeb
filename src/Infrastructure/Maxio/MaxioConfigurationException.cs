using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio integration is invoked but required configuration (Maxio:ApiKey,
/// Maxio:Subdomain / Maxio:BaseUrl, Maxio:ProductFamilyHandle) is missing or invalid.
/// The message names configuration keys and environment variables only — never values.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }

    public MaxioConfigurationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}