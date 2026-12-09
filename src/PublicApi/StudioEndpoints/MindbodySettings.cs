using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The <c>Mindbody:</c> configuration section. Nothing here is hard-coded; every value comes from configuration
/// (user-secrets, environment, ...).
/// </summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string ApiKey { get; init; } = "";
    public string SiteId { get; init; } = "";
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
    public string? BaseUrl { get; init; }

    public int SiteIdNumber => int.Parse(SiteId.Trim());

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var s = new MindbodySettings
        {
            ApiKey = configuration[$"{SECTION}:ApiKey"] ?? "",
            SiteId = configuration[$"{SECTION}:SiteId"] ?? "",
            Username = configuration[$"{SECTION}:Username"] ?? "",
            Password = configuration[$"{SECTION}:Password"] ?? "",
            BaseUrl = configuration[$"{SECTION}:BaseUrl"],
        };
        s.Validate();
        return s;
    }

    /// <summary>Fail fast: every part of the credential must be present and non-blank.</summary>
    public void Validate()
    {
        foreach (var (name, value) in new[]
                 {
                     ("ApiKey", ApiKey), ("SiteId", SiteId), ("Username", Username), ("Password", Password)
                 })
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"Configuration value '{SECTION}:{name}' is missing or blank.");
            }
        }

        if (!int.TryParse(SiteId.Trim(), out _))
        {
            throw new InvalidOperationException($"Configuration value '{SECTION}:SiteId' must be a number.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"Configuration value '{SECTION}:BaseUrl' must be an absolute URL.");
        }
    }
}
