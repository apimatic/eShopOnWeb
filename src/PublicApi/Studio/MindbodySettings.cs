using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. Nothing here has a default value.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var s = new MindbodySettings
        {
            ApiKey = configuration[$"{SECTION}:ApiKey"],
            SiteId = configuration[$"{SECTION}:SiteId"],
            Username = configuration[$"{SECTION}:Username"],
            Password = configuration[$"{SECTION}:Password"],
            BaseUrl = configuration[$"{SECTION}:BaseUrl"],
        };
        s.Validate();
        return s;
    }

    /// <summary>Refuses to start the host when a required setting is missing or blank (names only, never values).</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SECTION}:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{SECTION}:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{SECTION}:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{SECTION}:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException("Mindbody settings are not configured: " + string.Join(", ", missing));
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SECTION}:BaseUrl is not an absolute URL.");
    }
}
