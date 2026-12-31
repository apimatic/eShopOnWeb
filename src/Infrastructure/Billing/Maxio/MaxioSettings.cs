using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Keep <see cref="ApiKey"/> in user-secrets or the environment.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && ResolveBaseAddress() is not null;

    public Uri? ResolveBaseAddress()
    {
        string url;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            url = BaseUrl;
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain) && Uri.CheckHostName(Subdomain) == UriHostNameType.Dns)
        {
            // Server template of the specification's default (US) environment.
            url = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            return null;
        }

        // Without the trailing slash, relative request paths would replace the last segment of a base path.
        if (!url.EndsWith('/')) url += "/";

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }
}
