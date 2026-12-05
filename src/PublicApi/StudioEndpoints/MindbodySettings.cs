using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    /// <summary>Binds the section and refuses to start when a required part is missing or blank.</summary>
    public static MindbodySettings LoadAndValidate(IConfiguration configuration)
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

        foreach (var (key, value) in new[]
        {
            ("ApiKey", settings.ApiKey), ("SiteId", settings.SiteId),
            ("Username", settings.Username), ("Password", settings.Password),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException(
                    $"{SectionName}:{key} is not configured. Set it with user-secrets or the host configuration before starting the app.");
            }
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute URL when it is set.");
        }

        return settings;
    }
}
