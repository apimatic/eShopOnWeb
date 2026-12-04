using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value has a default; none is hard-coded.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Refuses to let the host start when a required setting is missing or blank.</summary>
    public void Validate()
    {
        Require(ApiKey, nameof(ApiKey));
        Require(SiteId, nameof(SiteId));
        Require(Username, nameof(Username));
        Require(Password, nameof(Password));
    }

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"{SECTION}:{name} is not configured. Set it with user-secrets or the deployment's configuration before starting the app.");
        }
    }
}
