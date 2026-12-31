using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing site, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the site, i.e. "acme" for https://acme.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>API handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Used as is instead of the address derived from <see cref="Subdomain"/>, for instance for a site
    /// in the EU environment (https://acme.ebilling.maxio.com).
    /// </summary>
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();
        // Without the trailing slash, resolving a relative URI would drop the last path segment.
        return new Uri(address.EndsWith('/') ? address : address + "/", UriKind.Absolute);
    }
}
