using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. None of these values is hard-coded.</summary>
public sealed class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Binds the section and refuses to continue when a required value is missing or blank.</summary>
    public static MindbodySettings LoadAndValidate(IConfiguration configuration)
    {
        var settings = new MindbodySettings
        {
            ApiKey = configuration[$"{SECTION}:ApiKey"] ?? string.Empty,
            SiteId = configuration[$"{SECTION}:SiteId"] ?? string.Empty,
            Username = configuration[$"{SECTION}:Username"] ?? string.Empty,
            Password = configuration[$"{SECTION}:Password"] ?? string.Empty,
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
                " (user-secrets, environment or deployment configuration) before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SECTION}:BaseUrl must be an absolute URL when it is set.");
        }

        return settings;
    }
}
