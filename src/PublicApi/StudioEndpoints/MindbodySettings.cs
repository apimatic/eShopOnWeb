using System;
using System.Collections.Generic;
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
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var s = new MindbodySettings
        {
            ApiKey = configuration[$"{SectionName}:ApiKey"] ?? string.Empty,
            SiteId = configuration[$"{SectionName}:SiteId"] ?? string.Empty,
            Username = configuration[$"{SectionName}:Username"] ?? string.Empty,
            Password = configuration[$"{SectionName}:Password"] ?? string.Empty,
            BaseUrl = configuration[$"{SectionName}:BaseUrl"],
        };
        if (string.IsNullOrWhiteSpace(s.BaseUrl)) s.BaseUrl = null;

        // Fail fast at startup. Only the key names are reported, never values.
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody is not configured. Missing or blank setting(s): " + string.Join(", ", missing) +
                ". Set them via user-secrets or your secret store before starting the app.");
        }
        if (!int.TryParse(s.SiteId, out _))
        {
            throw new InvalidOperationException($"{SectionName}:SiteId must be a whole number.");
        }
        return s;
    }
}
