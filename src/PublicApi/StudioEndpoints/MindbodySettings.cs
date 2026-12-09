using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Binds the section and refuses to continue when a required part is missing or blank.</summary>
    public static MindbodySettings LoadAndValidate(IConfiguration configuration)
    {
        var settings = new MindbodySettings
        {
            ApiKey = configuration[$"{SECTION}:ApiKey"],
            SiteId = configuration[$"{SECTION}:SiteId"],
            Username = configuration[$"{SECTION}:Username"],
            Password = configuration[$"{SECTION}:Password"],
            BaseUrl = configuration[$"{SECTION}:BaseUrl"],
        };

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SECTION}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{SECTION}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{SECTION}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{SECTION}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody is not configured. Set " + string.Join(", ", missing) +
                " (for example with dotnet user-secrets) before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SECTION}:BaseUrl is not an absolute URL.");
        }

        return settings;
    }
}
