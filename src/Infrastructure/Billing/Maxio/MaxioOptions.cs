using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings for Maxio Advanced Billing, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Secret. Supply through user-secrets, an environment variable or a key vault.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The Maxio site. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>API handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The API base address, without a trailing slash.</summary>
    /// <exception cref="InvalidOperationException">The settings are incomplete or malformed.</exception>
    public string GetValidatedBaseAddress()
    {
        Require(ApiKey, nameof(ApiKey));
        Require(ProductFamilyHandle, nameof(ProductFamilyHandle));

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            Require(Subdomain, nameof(Subdomain));
            return $"https://{Subdomain}.chargify.com";
        }

        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
        }

        return BaseUrl.TrimEnd('/');
    }

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{CONFIG_NAME}:{name} is not configured.");
        }
    }
}
