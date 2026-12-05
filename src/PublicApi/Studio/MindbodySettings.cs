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
    /// <summary>Optional override of the API base address; used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Binds the section and refuses to start when a required part is missing or blank.</summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(settings.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(settings.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("Missing Mindbody settings: " + string.Join(", ", missing));
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Mindbody:BaseUrl must be an absolute http(s) address.");
        }

        return settings;
    }
}
