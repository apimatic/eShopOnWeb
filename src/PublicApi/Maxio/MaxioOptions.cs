using System;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string Environment { get; set; } = "US";
    public string? BaseUrl { get; set; }

    public ServerEnvironment ToServerEnvironment()
    {
        if (string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        if (string.Equals(Environment, "US", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Us;
        }

        throw new InvalidOperationException(
            "Maxio:Environment is not configured correctly. Set it to 'US' or 'EU'.");
    }
}
