using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The Mindbody settings, bound from the "Mindbody:" configuration section.</summary>
public class StudioOptions
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional override of the API base address, used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Reads the section and refuses (throws) when a required setting is missing or blank.</summary>
    public static StudioOptions Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var options = new StudioOptions
        {
            ApiKey = section["ApiKey"] ?? string.Empty,
            SiteId = section["SiteId"] ?? string.Empty,
            Username = section["Username"] ?? string.Empty,
            Password = section["Password"] ?? string.Empty,
            BaseUrl = section["BaseUrl"],
        };

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(options.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(options.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(options.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them through user-secrets or configuration before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl)) options.BaseUrl = null;
        return options;
    }
}
