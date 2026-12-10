using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. Nothing here has a default value.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Reads and validates the section; the host refuses to start when a value is missing or blank.</summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var settings = new MindbodySettings
        {
            ApiKey = section["ApiKey"] ?? string.Empty,
            SiteId = section["SiteId"] ?? string.Empty,
            Username = section["Username"] ?? string.Empty,
            Password = section["Password"] ?? string.Empty,
            BaseUrl = section["BaseUrl"],
        };

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with dotnet user-secrets or the configuration provider of your deployment.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Mindbody:BaseUrl is set but is not an absolute URL.");
        }

        return settings;
    }
}
