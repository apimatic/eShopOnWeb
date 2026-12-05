using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The `Mindbody:` configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Reads and validates the section. Throws (so the host refuses to start) when a credential part is missing or blank.
    /// Never echoes a value.
    /// </summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = new MindbodySettings();
        configuration.GetSection(SectionName).Bind(settings);

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Mindbody settings are not configured: {string.Join(", ", missing)}. " +
                "Set them with user-secrets or your secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl is not an absolute URL.");
        }

        return settings;
    }
}
