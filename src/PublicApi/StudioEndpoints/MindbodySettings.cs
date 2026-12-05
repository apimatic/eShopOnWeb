using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the "Mindbody:" configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override; used verbatim as the API's base address when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the keys that are missing (names only, never values).</summary>
    public string? Validate()
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
            return "Mindbody settings are not configured: " + string.Join(", ", missing);
        if (!int.TryParse(SiteId, out _))
            return $"{SectionName}:SiteId must be an integer";
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            return $"{SectionName}:BaseUrl must be an absolute URL";
        return null;
    }
}
