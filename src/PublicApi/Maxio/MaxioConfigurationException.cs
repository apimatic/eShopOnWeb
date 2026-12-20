using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The configured Maxio site/catalog could not be used.</summary>
public sealed class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message) { }

    public MaxioConfigurationException(string message, Exception innerException)
        : base(message, innerException) { }
}
