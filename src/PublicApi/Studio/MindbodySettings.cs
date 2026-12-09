using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody</c> configuration section. No values are defaulted here.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Reads the section and refuses (throws) when any required part is missing or blank.</summary>
    public static MindbodySettings LoadAndValidate(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException("Mindbody is not configured. Set (user-secrets or environment): " + string.Join(", ", missing));
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
            s.BaseUrl = null;
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SectionName}:BaseUrl is not an absolute URL.");
        return s;
    }
}
