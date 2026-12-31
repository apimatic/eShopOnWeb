using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Bound from the "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The Maxio site to use. Ignored when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>The product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. The API base address to use as is, e.g. for a site hosted in Maxio's EU environment.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <exception cref="BillingConfigurationException">A required setting is missing or malformed.</exception>
    public void Validate()
    {
        Require(ApiKey, nameof(ApiKey));
        Require(ProductFamilyHandle, nameof(ProductFamilyHandle));
        GetApiBaseAddress();
    }

    /// <exception cref="BillingConfigurationException">No valid address can be determined.</exception>
    public Uri GetApiBaseAddress()
    {
        string address;
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            Require(Subdomain, nameof(Subdomain));
            address = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            address = BaseUrl;
        }

        // Without a trailing slash, HttpClient would drop the last path segment of the base address.
        if (!address.EndsWith('/'))
        {
            address += "/";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException($"The Maxio API base address '{address}' is not a valid http(s) URL.");
        }

        return uri;
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new BillingConfigurationException($"The setting '{CONFIG_NAME}:{key}' is missing.");
        }
    }
}
