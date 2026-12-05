using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the "Mindbody" configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names of the required settings that are missing or blank.</summary>
    public IReadOnlyList<string> MissingKeys()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{SectionName}:{nameof(SiteId)}");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{SectionName}:{nameof(Username)}");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{SectionName}:{nameof(Password)}");
        return missing;
    }
}
