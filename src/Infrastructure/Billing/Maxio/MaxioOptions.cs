using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. When set it is used as the API base address instead of one derived from
    /// <see cref="Subdomain"/>. EU-hosted sites need this (https://{subdomain}.ebilling.maxio.com).
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && ResolveBaseAddress() != null;

    public Uri? ResolveBaseAddress()
    {
        var url = !string.IsNullOrWhiteSpace(BaseUrl) ? BaseUrl.Trim()
            : !string.IsNullOrWhiteSpace(Subdomain) ? $"https://{Subdomain.Trim()}.chargify.com"
            : null;

        if (url == null)
        {
            return null;
        }

        // Request paths are relative, so without a trailing slash a path prefix in BaseUrl would be dropped.
        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }
}
