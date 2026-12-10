using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
        => configuration.GetSection(SectionName).Get<MindbodySettings>() ?? new MindbodySettings();

    /// <summary>Names (never values) of required settings that are missing or blank.</summary>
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
