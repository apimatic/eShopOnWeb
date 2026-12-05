using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the "Mindbody:" configuration section. No value is hard-coded.</summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional override of the API base address, used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodyOptions o) =>
        !string.IsNullOrWhiteSpace(o.ApiKey)
        && !string.IsNullOrWhiteSpace(o.SiteId)
        && !string.IsNullOrWhiteSpace(o.Username)
        && !string.IsNullOrWhiteSpace(o.Password)
        && (string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _));
}
