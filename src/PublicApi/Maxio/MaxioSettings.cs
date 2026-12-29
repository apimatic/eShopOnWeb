using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section. Nothing here has a default value:
/// the secret and site are supplied by user-secrets / environment / a secret store.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (HTTP Basic username).</summary>
    [Required]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Maxio site subdomain.</summary>
    [Required]
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family whose plans this application offers.</summary>
    [Required]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns a message naming the offending key (never its value), or null when valid.</summary>
    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return $"{SectionName}:{nameof(ApiKey)} is not configured.";
        if (string.IsNullOrWhiteSpace(s.Subdomain)) return $"{SectionName}:{nameof(Subdomain)} is not configured.";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) return $"{SectionName}:{nameof(ProductFamilyHandle)} is not configured.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            return $"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL.";
        return null;
    }
}
