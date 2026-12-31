using System;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. The API key belongs in user-secrets or a secret
/// store, never in appsettings.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    /// <summary>The product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Replaces the address derived from <see cref="Subdomain"/>, which is a US site
    /// (chargify.com). EU sites must set it, e.g. https://{subdomain}.ebilling.maxio.com.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl.Trim();
        }
        else
        {
            var subdomain = Subdomain?.Trim();
            if (string.IsNullOrEmpty(subdomain) || Uri.CheckHostName(subdomain) != UriHostNameType.Dns)
            {
                throw new BillingConfigurationException("Maxio:Subdomain is missing or is not a valid subdomain.");
            }
            address = $"https://{subdomain}.chargify.com";
        }

        // Without the trailing slash, relative paths would replace the last segment of the address.
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException("Maxio:BaseUrl is not an absolute http(s) address.");
        }

        return uri;
    }

    public string GetApiKey() => Required(ApiKey, nameof(ApiKey));

    public string GetProductFamilyHandle() => Required(ProductFamilyHandle, nameof(ProductFamilyHandle));

    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new BillingConfigurationException($"Maxio:{name} is not configured.")
            : value.Trim();
}
