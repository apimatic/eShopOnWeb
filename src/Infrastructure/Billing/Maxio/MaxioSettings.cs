using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. ApiKey is a secret: supply it through
/// user-secrets or the environment, never through a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site's subdomain, used to derive the API address when BaseUrl is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address, used as is instead of one derived from Subdomain.</summary>
    public string? BaseUrl { get; set; }

    public string? GetValidationError()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            return $"{CONFIG_NAME}:{nameof(ApiKey)} is required.";
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            return $"{CONFIG_NAME}:{nameof(ProductFamilyHandle)} is required.";
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? null
                : $"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute http(s) URL.";
        }

        return Regex.IsMatch(Subdomain ?? "", "^[A-Za-z0-9-]+$")
            ? null
            : $"{CONFIG_NAME}:{nameof(Subdomain)} must be a site subdomain when {CONFIG_NAME}:{nameof(BaseUrl)} is not set.";
    }

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();

        // Without a trailing slash, resolving a relative path would drop the last segment of the address.
        return new Uri(address.EndsWith('/') ? address : address + "/");
    }
}
