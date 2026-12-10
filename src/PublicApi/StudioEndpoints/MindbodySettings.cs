using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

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

        // Fail fast: every part of the credential is checked (a blank part is not a missing one).
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them through user-secrets, environment variables (Mindbody__ApiKey style) or another configuration provider.");
        }

        if (!int.TryParse(settings.SiteId, out _))
        {
            throw new InvalidOperationException("Mindbody:SiteId must be an integer.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
        }

        return settings;
    }
}
