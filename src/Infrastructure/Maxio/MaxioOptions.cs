using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. Keep the API key in
/// user-secrets or another secret store, never in a settings file.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, it is used as the API base address instead of the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The API base address with a trailing slash, or null if it cannot be determined.</summary>
    public Uri? ResolveBaseAddress()
    {
        string? address = null;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            address = $"https://{Subdomain.Trim()}.chargify.com";
        }

        // Without the trailing slash, relative paths would replace the last segment of BaseUrl.
        return address is not null
            && Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && ResolveBaseAddress() is not null;
}
