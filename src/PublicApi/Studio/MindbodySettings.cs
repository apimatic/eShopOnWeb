using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string CONFIG_NAME = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Reads the section and refuses to continue when a required part is missing or blank.</summary>
    public static MindbodySettings LoadAndValidate(IConfiguration configuration)
    {
        var settings = configuration.GetSection(CONFIG_NAME).Get<MindbodySettings>() ?? new MindbodySettings();
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{CONFIG_NAME}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{CONFIG_NAME}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{CONFIG_NAME}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{CONFIG_NAME}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody is not configured. Set " + string.Join(", ", missing) +
                " (user-secrets, environment variables or a secret store) before starting the app.");
        }
        return settings;
    }
}
