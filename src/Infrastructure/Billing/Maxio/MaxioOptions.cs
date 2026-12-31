using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings from the <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Replaces the address otherwise derived from <see cref="Subdomain"/>, which assumes a
    /// US-hosted site; EU-hosted sites need this set.
    /// </summary>
    public string? BaseUrl { get; set; }

    public IReadOnlyList<string> GetMissingSettings()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            missing.Add($"{SectionName}:{nameof(ApiKey)}");
        }
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        }
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            missing.Add($"{SectionName}:{nameof(Subdomain)}");
        }
        return missing;
    }

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;

        // Without the trailing slash, relative paths would replace the last segment of the base address.
        if (!address.EndsWith('/'))
        {
            address += "/";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException(
                $"{SectionName}:{nameof(BaseUrl)} or {SectionName}:{nameof(Subdomain)} does not form a valid URL.");
        }

        return uri;
    }
}
