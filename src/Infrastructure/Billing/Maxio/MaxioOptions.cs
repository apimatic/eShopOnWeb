using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings for Maxio Advanced Billing, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>API key. A secret: supply it through user-secrets or the environment.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain. Ignored when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used as-is instead of the one derived from <see cref="Subdomain"/>
    /// (for example for an EU-hosted site or a test double).
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && (!string.IsNullOrWhiteSpace(BaseUrl) || !string.IsNullOrWhiteSpace(Subdomain));

    /// <summary>
    /// The base address requests are made against, always ending in "/" so that relative paths are
    /// appended to it rather than replacing its last segment.
    /// </summary>
    public Uri GetBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            address = $"https://{Subdomain.Trim()}.chargify.com";
        }
        else
        {
            throw new BillingConfigurationException($"Set {SectionName}:Subdomain or {SectionName}:BaseUrl.");
        }

        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException(
                $"{SectionName}:BaseUrl or {SectionName}:Subdomain does not form a valid http(s) address.");
        }

        return uri;
    }
}
