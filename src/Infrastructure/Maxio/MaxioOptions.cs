using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing site, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>API key of the site. A secret: supply it through user-secrets, environment or a vault.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The site's subdomain, i.e. {site} in the spec's server URL https://{site}.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Replaces the address derived from <see cref="Subdomain"/>, e.g. for a site hosted in the EU.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();

        // HttpClient drops the last path segment of a base address that does not end in a slash.
        return new Uri(address.EndsWith('/') ? address : address + "/", UriKind.Absolute);
    }
}
