using System;
using System.Diagnostics.CodeAnalysis;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing settings, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>API key of the Maxio site. A secret: supply it via user-secrets or the environment.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address. When set it is used instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// How Maxio collects payment for new subscriptions. No card is captured here, so the default is
    /// "remittance" (invoice the customer). Sites on the legacy Statements architecture use "invoice".
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public bool TryGetBaseAddress([NotNullWhen(true)] out Uri? baseAddress)
    {
        baseAddress = null;

        var url = BaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
            {
                return false;
            }
            url = $"https://{Subdomain.Trim()}.chargify.com";
        }

        // Request paths are relative, so without a trailing slash any path in the base address is lost.
        url = url.EndsWith('/') ? url : url + "/";

        return Uri.TryCreate(url, UriKind.Absolute, out baseAddress)
            && (baseAddress.Scheme == Uri.UriSchemeHttps || baseAddress.Scheme == Uri.UriSchemeHttp);
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && TryGetBaseAddress(out _);
}
