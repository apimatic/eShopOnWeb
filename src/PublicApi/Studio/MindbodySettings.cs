using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The "Mindbody:" configuration section. No value is defaulted or hard-coded.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string ApiKey { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    /// <summary>Optional. When set, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SECTION}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add($"{SECTION}:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add($"{SECTION}:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add($"{SECTION}:Password");
        if (missing.Count > 0)
        {
            // Fail fast at startup rather than on the first call. Names only, never values.
            throw new InvalidOperationException(
                "Mindbody is not configured. Set (user-secrets or environment): " + string.Join(", ", missing));
        }
        if (string.IsNullOrWhiteSpace(settings.BaseUrl)) settings.BaseUrl = null;
        return settings;
    }
}
