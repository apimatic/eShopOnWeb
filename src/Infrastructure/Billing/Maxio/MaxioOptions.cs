using System;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings of the Maxio Advanced Billing site, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>API key of the site. A secret: supply it through user-secrets, the environment or a vault.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the site, the "acme" in https://acme.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>API handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used instead of the one derived from <see cref="Subdomain"/>. Needed for sites
    /// hosted in the EU (https://{subdomain}.ebilling.maxio.com) or to go through a proxy.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Returns what is wrong with the settings, never including their values, or null when they are usable.
    /// </summary>
    public string? GetValidationError()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return $"{CONFIG_NAME}:{nameof(ApiKey)} is not set.";
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) return $"{CONFIG_NAME}:{nameof(ProductFamilyHandle)} is not set.";

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? null
                : $"{CONFIG_NAME}:{nameof(BaseUrl)} is not an absolute http(s) URL.";
        }

        if (string.IsNullOrWhiteSpace(Subdomain)) return $"Neither {CONFIG_NAME}:{nameof(Subdomain)} nor {CONFIG_NAME}:{nameof(BaseUrl)} is set.";
        return Subdomain.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? null : $"{CONFIG_NAME}:{nameof(Subdomain)} is not a valid subdomain.";
    }

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;
        // Without the trailing slash, HttpClient would drop the last path segment of the base address.
        return new Uri(address.EndsWith('/') ? address : address + "/");
    }
}
