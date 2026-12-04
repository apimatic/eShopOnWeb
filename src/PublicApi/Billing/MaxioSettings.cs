using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public bool IsEu => Environment!.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase);

    public static bool IsValid(MaxioSettings s, out string error)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) { error = "Maxio:ApiKey is not configured."; return false; }
        if (string.IsNullOrWhiteSpace(s.Environment) ||
            !(s.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase) ||
              s.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase)))
        { error = "Maxio:Environment must be US or EU."; return false; }
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(s.Subdomain)) { error = "Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set)."; return false; }
        }
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
        { error = "Maxio:BaseUrl must be an absolute http(s) URL."; return false; }
        error = string.Empty;
        return true;
    }
}
