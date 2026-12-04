using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Maxio:ApiKey is not configured.";
        if (string.IsNullOrWhiteSpace(s.Subdomain)) return "Maxio:Subdomain is not configured.";
        if (string.IsNullOrWhiteSpace(s.Environment)) return "Maxio:Environment is not configured.";
        if (!string.Equals(s.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(s.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            return "Maxio:Environment must be US or EU.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            return "Maxio:BaseUrl must be an absolute URL when set.";
        return null;
    }
}
