using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. Read live from <see cref="IConfiguration"/> so a rotated secret is picked up without a restart.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Read(IConfiguration configuration)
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

    /// <summary>Names the missing keys (never their values). Null when the settings are usable.</summary>
    public string? Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add("Mindbody:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(SiteId)) problems.Add("Mindbody:SiteId is not configured");
        if (string.IsNullOrWhiteSpace(Username)) problems.Add("Mindbody:Username is not configured");
        if (string.IsNullOrWhiteSpace(Password)) problems.Add("Mindbody:Password is not configured");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add("Mindbody:BaseUrl is not an absolute URI");
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }
}
