using System;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Settings bound from the "Maxio" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// How new subscriptions are collected. The shop captures no card details, so the default is invoice
    /// ("remittance") billing; with "automatic" Maxio rejects a signup that has no payment method on file.
    /// Sites on the legacy Statements architecture call this "invoice".
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Returns the settings that are missing, or null when the integration is usable.</summary>
    public string? DescribeMissingSettings()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return $"{SectionName}:{nameof(ApiKey)} is not set.";
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) return $"{SectionName}:{nameof(ProductFamilyHandle)} is not set.";
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            return $"Neither {SectionName}:{nameof(Subdomain)} nor {SectionName}:{nameof(BaseUrl)} is set.";
        }
        return null;
    }

    public Uri GetBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl.Trim();
        }
        else
        {
            var subdomain = Subdomain?.Trim() ?? string.Empty;
            if (!Regex.IsMatch(subdomain, "^[A-Za-z0-9-]+$"))
            {
                throw new BillingConfigurationException($"{SectionName}:{nameof(Subdomain)} is not a valid site subdomain.");
            }
            address = $"https://{subdomain}.chargify.com";
        }

        // Relative request paths are resolved against the base address, which needs a trailing slash
        // to keep any path the base URL already has.
        if (!address.EndsWith('/')) address += "/";

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.");
        }
        return uri;
    }
}
