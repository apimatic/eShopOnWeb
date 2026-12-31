using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings from the <c>Maxio:</c> configuration section. Keep the API key in user secrets or another
/// secret store, never in appsettings.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is the API base address, instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && (!string.IsNullOrWhiteSpace(BaseUrl) || !string.IsNullOrWhiteSpace(Subdomain));

    /// <summary>
    /// The base address requests are made relative to. It always ends in a slash so that a path in
    /// <see cref="BaseUrl"/> is kept.
    /// </summary>
    public Uri ResolveBaseAddress()
    {
        var address = !string.IsNullOrWhiteSpace(BaseUrl)
            ? BaseUrl.Trim()
            : $"https://{Subdomain?.Trim()}.chargify.com";

        if (!address.EndsWith('/'))
        {
            address += "/";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException(
                $"The Maxio API address built from {SectionName}:{nameof(BaseUrl)} or {SectionName}:{nameof(Subdomain)} is not a valid http(s) URL.");
        }

        return uri;
    }
}
