using System;
using System.Diagnostics.CodeAnalysis;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings of the Maxio Advanced Billing site, bound from the <c>Maxio</c> configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Site subdomain; used to derive the US-hosted API address.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. When set it is the API base address and <see cref="Subdomain"/> is not used.
    /// Required for EU-hosted sites.
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool TryGetBaseAddress([NotNullWhen(true)] out Uri? baseAddress)
    {
        baseAddress = null;

        string url;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            url = BaseUrl;
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            url = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            return false;
        }

        // Relative request paths are resolved against the address, which needs a trailing slash to keep any path.
        if (!url.EndsWith('/')) url += "/";

        return Uri.TryCreate(url, UriKind.Absolute, out baseAddress)
            && (baseAddress.Scheme == Uri.UriSchemeHttps || baseAddress.Scheme == Uri.UriSchemeHttp);
    }
}
