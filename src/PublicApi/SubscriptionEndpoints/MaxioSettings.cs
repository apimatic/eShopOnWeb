using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the "Maxio" configuration section. Values are never hard-coded or committed:
/// supply them through user-secrets / environment / a secret store.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (used as the Basic-auth user name).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this application offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioSettings s) => Validate(s) is null;

    /// <summary>Returns an error naming the missing configuration KEY (never a value), or null.</summary>
    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return $"{CONFIG_NAME}:{nameof(ApiKey)} is not configured.";
        if (string.IsNullOrWhiteSpace(s.Subdomain)) return $"{CONFIG_NAME}:{nameof(Subdomain)} is not configured.";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) return $"{CONFIG_NAME}:{nameof(ProductFamilyHandle)} is not configured.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            return $"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute http(s) URL.";
        return null;
    }
}
