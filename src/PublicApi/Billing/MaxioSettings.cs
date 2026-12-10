using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the names of the settings that are missing or invalid (never their values).</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return $"{SectionName}:ApiKey is not configured";
        if (string.IsNullOrWhiteSpace(Subdomain)) return $"{SectionName}:Subdomain is not configured";
        if (string.IsNullOrWhiteSpace(Environment)) return $"{SectionName}:Environment is not configured";
        if (!Environment.Trim().Equals("us", StringComparison.OrdinalIgnoreCase)
            && !Environment.Trim().Equals("eu", StringComparison.OrdinalIgnoreCase))
            return $"{SectionName}:Environment must be 'US' or 'EU'";
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            return $"{SectionName}:BaseUrl must be an absolute http(s) URL";
        return null;
    }
}
