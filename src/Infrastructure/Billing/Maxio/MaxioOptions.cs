using System;
using System.Diagnostics.CodeAnalysis;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Settings bound from the <c>Maxio</c> configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address. When set it is used as-is instead of the US host derived from
    /// <see cref="Subdomain"/>; EU-hosted sites set it to their <c>ebilling.maxio.com</c> host.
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
            url = $"https://{Subdomain.Trim()}.chargify.com";
        }
        else
        {
            return false;
        }

        // Without the trailing slash, relative request paths would replace the last path segment.
        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        baseAddress = uri;
        return true;
    }
}
