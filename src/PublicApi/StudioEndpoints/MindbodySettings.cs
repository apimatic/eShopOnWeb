using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section. No value is hard-coded.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
        settings.Validate();
        return settings;
    }

    /// <summary>Fails the host at startup, naming each missing key (never a value).</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SECTION}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{SECTION}:{nameof(SiteId)}");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{SECTION}:{nameof(Username)}");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{SECTION}:{nameof(Password)}");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them via user-secrets or the environment.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException($"{SECTION}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
        }
    }
}
