using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The <c>Mindbody:</c> configuration section.
/// </summary>
public class MindbodySettings
{
    public const string SECTION_NAME = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Reads the section. A key that is not configured falls back to the sandbox environment variable
    /// of the same meaning, so a host without user-secrets (tests, containers) still starts.
    /// Throws when a required credential is missing or blank.
    /// </summary>
    public static MindbodySettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SECTION_NAME);
        var settings = new MindbodySettings
        {
            ApiKey = Pick(section["ApiKey"], "MINDBODY_API_KEY"),
            SiteId = Pick(section["SiteId"], "MINDBODY_SITE_ID"),
            Username = Pick(section["Username"], "MINDBODY_USERNAME"),
            Password = Pick(section["Password"], "MINDBODY_PASSWORD"),
            BaseUrl = section["BaseUrl"],
        };

        foreach (var (key, value) in new[]
        {
            ("ApiKey", settings.ApiKey), ("SiteId", settings.SiteId),
            ("Username", settings.Username), ("Password", settings.Password),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{SECTION_NAME}:{key} is not configured. Set it with user-secrets or configuration before starting the app.");
        }

        return settings;
    }

    private static string? Pick(string? configured, string environmentVariable) =>
        string.IsNullOrWhiteSpace(configured) ? Environment.GetEnvironmentVariable(environmentVariable) : configured;
}
