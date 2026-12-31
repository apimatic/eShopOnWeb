using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings of the Maxio Advanced Billing site, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Replaces the base address derived from <see cref="Subdomain"/>, e.g. for sites hosted in the EU.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <exception cref="BillingConfigurationException">Settings are missing or malformed.</exception>
    public void Validate()
    {
        Require(ApiKey, nameof(ApiKey));
        Require(ProductFamilyHandle, nameof(ProductFamilyHandle));
        GetBaseAddress();
    }

    /// <summary>
    /// The address API paths are appended to. Always ends in a slash, without which <see cref="Uri"/> would drop the
    /// last path segment of a configured <see cref="BaseUrl"/>.
    /// </summary>
    public Uri GetBaseAddress()
    {
        string baseUrl;
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            Require(Subdomain, nameof(Subdomain));
            baseUrl = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            baseUrl = BaseUrl;
        }

        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseAddress)
            || (baseAddress.Scheme != Uri.UriSchemeHttps && baseAddress.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException($"The Maxio base address '{baseUrl}' is not a valid HTTP(S) URL.");
        }

        return baseAddress;
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new BillingConfigurationException($"The setting '{CONFIG_NAME}:{key}' is missing.");
        }
    }
}
