using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the key, never the value) when a required setting is missing or blank.</summary>
    public void EnsureValid()
    {
        Require(ApiKey, nameof(ApiKey));
        Require(SiteId, nameof(SiteId));
        Require(Username, nameof(Username));
        Require(Password, nameof(Password));
    }

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"{SectionName}:{name} is not configured. Set it with user-secrets, an environment variable or your secret store before starting the app.");
    }
}
