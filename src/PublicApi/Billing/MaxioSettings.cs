using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section. No value is hard-coded or stored in the repository.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool Validate(MaxioSettings s)
    {
        return !string.IsNullOrWhiteSpace(s.ApiKey)
            && !string.IsNullOrWhiteSpace(s.Subdomain)
            && (string.Equals(s.Environment, "US", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Environment, "EU", StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(s.BaseUrl)
                || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")));
    }
}
