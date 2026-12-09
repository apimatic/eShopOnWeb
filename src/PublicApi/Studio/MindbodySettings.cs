using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The <c>Mindbody:</c> configuration section. Nothing here has a default: values come from
/// user-secrets in development and from the environment elsewhere.
/// </summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        return new MindbodySettings
        {
            ApiKey = section["ApiKey"],
            SiteId = section["SiteId"],
            Username = section["Username"],
            Password = section["Password"],
            BaseUrl = section["BaseUrl"],
        };
    }

    /// <summary>Refuses to start the host when a required value is missing or blank. Names keys, never values.</summary>
    public void EnsureValid()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with .NET user-secrets or environment variables (for example Mindbody__ApiKey).");
        }
    }
}
