using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class StudioSettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    /// <summary>Optional. When set, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total time the app spends on one studio request (the mobile app resends after that).</summary>
    public TimeSpan RequestBudget { get; set; } = TimeSpan.FromSeconds(25);

    public static StudioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<StudioSettings>() ?? new StudioSettings();
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets or your secret store.");
        }
        if (string.IsNullOrWhiteSpace(settings.BaseUrl)) settings.BaseUrl = null;
        return settings;
    }
}
