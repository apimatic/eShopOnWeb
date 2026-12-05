using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The <c>Mindbody:</c> configuration section. No value is hard-coded; the keys are read from
/// configuration (user-secrets, environment, ...).
/// </summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    /// <summary>Optional. When set it is the API's base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = new MindbodySettings
        {
            ApiKey = configuration[$"{SectionName}:ApiKey"] ?? "",
            SiteId = configuration[$"{SectionName}:SiteId"] ?? "",
            Username = configuration[$"{SectionName}:Username"] ?? "",
            Password = configuration[$"{SectionName}:Password"] ?? "",
            BaseUrl = configuration[$"{SectionName}:BaseUrl"],
        };
        settings.Validate();
        return settings;
    }

    /// <summary>Refuses to start when a required setting is missing or blank. Names only, never values.</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets or another configuration source.");
        }
    }

    public string? EffectiveBaseUrl => string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl;
}
