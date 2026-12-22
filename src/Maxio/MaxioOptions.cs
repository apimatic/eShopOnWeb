using System;

namespace Microsoft.eShopWeb.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing, formerly Chargify) integration.
/// Bound from the "Maxio" configuration section; values may also come from the
/// MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN / MAXIO_DEFAULT_PRODUCT_FAMILY environment
/// variables (see <see cref="MaxioServiceCollectionExtensions"/>). No values are
/// hard-coded here so the same build can run against any Maxio site and catalog.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (config: Maxio:ApiKey, env: MAXIO_API_KEY). Used as the Basic-auth username.</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (config: Maxio:Subdomain, env: MAXIO_SITE_SUBDOMAIN).
    /// Used to derive the API base address when <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Optional API base address override (config: Maxio:BaseUrl). When set, it is used
    /// verbatim instead of deriving https://{Subdomain}.chargify.com from the subdomain.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Handle of the Maxio product family that contains the subscribable plans
    /// (config: Maxio:ProductFamilyHandle, env: MAXIO_DEFAULT_PRODUCT_FAMILY).
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Resolves the Maxio API base address. <see cref="BaseUrl"/> wins when set;
    /// otherwise the address is derived from <see cref="Subdomain"/> using the
    /// server template published in the Maxio OpenAPI specification
    /// (https://{site}.chargify.com).
    /// </summary>
    public Uri ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return uri;
            }

            throw new InvalidOperationException(
                $"Maxio:BaseUrl '{BaseUrl}' is not a valid absolute http(s) URI.");
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            return new Uri($"https://{Subdomain.Trim()}.chargify.com");
        }

        throw new InvalidOperationException(
            "Maxio is not configured. Set Maxio:BaseUrl, or Maxio:Subdomain " +
            "(environment variable MAXIO_SITE_SUBDOMAIN), to point at the Maxio site.");
    }
}