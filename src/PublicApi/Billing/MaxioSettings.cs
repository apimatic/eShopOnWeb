using System;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, bound from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool TryParseEnvironment(string? value, out ServerEnvironment environment)
    {
        environment = ServerEnvironment.Us;
        if (string.Equals(value?.Trim(), "US", StringComparison.OrdinalIgnoreCase))
        {
            environment = ServerEnvironment.Us;
            return true;
        }
        if (string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
        {
            environment = ServerEnvironment.Eu;
            return true;
        }
        return false;
    }

    /// <summary>Returns a problem description (never a value) or null when the settings are usable.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return "Maxio:ApiKey is not configured.";
        if (string.IsNullOrWhiteSpace(Subdomain)) return "Maxio:Subdomain is not configured.";
        if (!TryParseEnvironment(Environment, out _)) return "Maxio:Environment must be set to US or EU.";
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl.Replace("{site}", "x"), UriKind.Absolute, out _))
            return "Maxio:BaseUrl is not a valid absolute URL.";
        return null;
    }
}
