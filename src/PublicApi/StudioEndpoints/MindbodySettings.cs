using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the "Mindbody:" configuration section. No values are ever hard-coded.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override, used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodySettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.SiteId)
        && !string.IsNullOrWhiteSpace(s.Username)
        && !string.IsNullOrWhiteSpace(s.Password)
        && (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.IsWellFormedUriString(s.BaseUrl, UriKind.Absolute));

    public const string INVALID_MESSAGE =
        "Mindbody settings are incomplete: Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password " +
        "must be configured (user-secrets or environment), and Mindbody:BaseUrl, when set, must be an absolute URL.";
}
