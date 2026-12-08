using System;
namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Validation messages name the configuration key and never echo a value.</summary>
    public static bool TryValidate(MaxioSettings s, out string error)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) { error = "Maxio:ApiKey is not configured."; return false; }
        if (string.IsNullOrWhiteSpace(s.Subdomain)) { error = "Maxio:Subdomain is not configured."; return false; }
        if (string.IsNullOrWhiteSpace(s.Environment)) { error = "Maxio:Environment is not configured."; return false; }
        if (!string.Equals(s.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(s.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
        {
            error = "Maxio:Environment must be US or EU.";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
        {
            error = "Maxio:BaseUrl must be an absolute URL when set.";
            return false;
        }
        error = string.Empty;
        return true;
    }
}
