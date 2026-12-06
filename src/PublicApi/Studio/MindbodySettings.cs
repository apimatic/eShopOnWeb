using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Reads the section and refuses to continue when a required key is missing or blank.
    /// Only key names are ever put in the message, never values.
    /// </summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = new MindbodySettings
        {
            ApiKey = configuration[$"{SECTION}:ApiKey"] ?? string.Empty,
            SiteId = configuration[$"{SECTION}:SiteId"] ?? string.Empty,
            Username = configuration[$"{SECTION}:Username"] ?? string.Empty,
            Password = configuration[$"{SECTION}:Password"] ?? string.Empty,
            BaseUrl = configuration[$"{SECTION}:BaseUrl"],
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
                    $"{SECTION}:{key} is not configured. Set it with dotnet user-secrets, an environment variable ({SECTION}__{key}) or another configuration source.");
            }
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl)) settings.BaseUrl = null;
        return settings;
    }
}
