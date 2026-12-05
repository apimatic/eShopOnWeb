using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Binds the section and refuses to start when a required part is missing or blank.</summary>
    public static MindbodySettings LoadAndValidate(IConfiguration configuration)
    {
        var s = new MindbodySettings
        {
            ApiKey = configuration[$"{SECTION}:ApiKey"] ?? string.Empty,
            SiteId = configuration[$"{SECTION}:SiteId"] ?? string.Empty,
            Username = configuration[$"{SECTION}:Username"] ?? string.Empty,
            Password = configuration[$"{SECTION}:Password"] ?? string.Empty,
            BaseUrl = configuration[$"{SECTION}:BaseUrl"],
        };
        if (string.IsNullOrWhiteSpace(s.BaseUrl)) s.BaseUrl = null;

        foreach (var (name, value) in new[]
        {
            ("ApiKey", s.ApiKey), ("SiteId", s.SiteId), ("Username", s.Username), ("Password", s.Password),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException(
                    $"{SECTION}:{name} is not configured. Set it with user-secrets or another configuration source before starting the app.");
        }
        if (!int.TryParse(s.SiteId, out _))
            throw new InvalidOperationException($"{SECTION}:SiteId must be a number.");
        if (s.BaseUrl is not null && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SECTION}:BaseUrl must be an absolute URL when set.");
        return s;
    }
}
