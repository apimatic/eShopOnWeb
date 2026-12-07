using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = new MindbodySettings
        {
            ApiKey = configuration[$"{SectionName}:ApiKey"] ?? string.Empty,
            SiteId = configuration[$"{SectionName}:SiteId"] ?? string.Empty,
            Username = configuration[$"{SectionName}:Username"] ?? string.Empty,
            Password = configuration[$"{SectionName}:Password"] ?? string.Empty,
            BaseUrl = configuration[$"{SectionName}:BaseUrl"]
        };

        // Every part is checked on its own: a blank part is not a missing one. Values are never echoed.
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody is not configured. Set " + string.Join(", ", missing) +
                " (user-secrets, environment or a secret store) before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
        }
        return settings;
    }
}
