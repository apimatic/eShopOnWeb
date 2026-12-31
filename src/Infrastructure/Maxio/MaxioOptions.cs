using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site subdomain, the {site} variable of the API server URL.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address. When set it replaces the one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && (!string.IsNullOrWhiteSpace(BaseUrl) || !string.IsNullOrWhiteSpace(Subdomain));

    /// <summary>
    /// The server URL is https://{site}.chargify.com, as in the API specification. Sites hosted
    /// elsewhere (the EU environment, a test double) set <see cref="BaseUrl"/>.
    /// </summary>
    public string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? BaseUrl
                : throw new BillingConfigurationException($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new BillingConfigurationException($"Neither {SectionName}:{nameof(BaseUrl)} nor {SectionName}:{nameof(Subdomain)} is set.");
        }

        return $"https://{Subdomain}.chargify.com";
    }

    public string RequireApiKey() => Require(ApiKey, nameof(ApiKey));

    public string RequireProductFamilyHandle() => Require(ProductFamilyHandle, nameof(ProductFamilyHandle));

    private static string Require(string? value, string name) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new BillingConfigurationException($"{SectionName}:{name} is not set.");
}
