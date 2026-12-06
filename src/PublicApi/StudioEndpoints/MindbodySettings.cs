using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API's base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodySettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.SiteId)
        && !string.IsNullOrWhiteSpace(s.Username)
        && !string.IsNullOrWhiteSpace(s.Password)
        && (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _));
}
