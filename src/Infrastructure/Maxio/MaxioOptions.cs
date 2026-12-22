using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section. No values are hard-coded: the same build runs against any
/// Maxio site and catalog.
///
/// Recognized keys:
///   Maxio:ApiKey               — Maxio Advanced Billing API key (env: MAXIO_API_KEY).
///   Maxio:Subdomain            — Maxio site subdomain; the API base is derived as
///                                https://{subdomain}.chargify.com (env: MAXIO_SITE_SUBDOMAIN).
///   Maxio:ProductFamilyHandle  — handle of the product family whose products are the
///                                subscribable plans (env: MAXIO_DEFAULT_PRODUCT_FAMILY).
///   Maxio:BaseUrl              — optional override; when set, used verbatim as the API
///                                base address instead of deriving one from the subdomain.
///   Maxio:DefaultProductHandle — optional handle of the plan used when a subscribe
///                                request does not specify one.
///   Maxio:TimeoutSeconds       — optional HTTP timeout for Maxio API calls (default 30).
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    public string? DefaultProductHandle { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Resolves the API base address. When <see cref="BaseUrl"/> is set it is used verbatim
    /// (with a trailing slash normalized, so relative resource paths combine correctly);
    /// otherwise the base is derived from <see cref="Subdomain"/> following the Maxio
    /// Advanced Billing convention: https://{subdomain}.chargify.com
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when neither BaseUrl nor Subdomain is configured, or BaseUrl is not an absolute http(s) address.</exception>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) address when set.");
            }

            return uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "The Maxio integration is not configured. Set Maxio:Subdomain (the API base is then derived as https://{subdomain}.chargify.com) or set Maxio:BaseUrl.");
        }

        return new Uri($"https://{Subdomain.Trim().TrimEnd('.')}.chargify.com/");
    }

    /// <summary>True when the options contain enough information to call the Maxio API.</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        (!string.IsNullOrWhiteSpace(BaseUrl) || !string.IsNullOrWhiteSpace(Subdomain));
}