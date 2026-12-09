using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Binds and validates; throws (so the host refuses to start) when a required value is missing or blank.</summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException("Missing Mindbody settings: " + string.Join(", ", missing)
                + ". Set them with dotnet user-secrets or Mindbody__* environment variables.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
            s.BaseUrl = null;
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute http(s) URL.");
        return s;
    }
}
