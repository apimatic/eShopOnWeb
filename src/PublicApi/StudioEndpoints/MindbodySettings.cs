using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address, used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Fails the host start when a required part is missing or blank. Never echoes a value.</summary>
    public static MindbodySettings LoadAndValidate(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with dotnet user-secrets or Mindbody__* environment variables.");
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) &&
            !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl is not an absolute URL.");
        }

        return settings;
    }
}
