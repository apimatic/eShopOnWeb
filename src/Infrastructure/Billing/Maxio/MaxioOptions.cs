using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>
    /// The site's subdomain. Not needed when <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// The product family whose products are offered as subscription plans.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used as is instead of the one derived from <see cref="Subdomain"/>
    /// (for example for sites hosted in the EU environment).
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;

        // Without the trailing slash, HttpClient would drop the last path segment when resolving relative URIs.
        return new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
    }
}
