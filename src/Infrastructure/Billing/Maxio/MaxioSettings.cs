using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Keep the values in user secrets or a secret store.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address instead of the one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && (string.IsNullOrWhiteSpace(BaseUrl)
            ? !string.IsNullOrWhiteSpace(Subdomain)
            : Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp));

    /// <summary>
    /// EU-hosted sites use a different host and must set <see cref="BaseUrl"/>.
    /// The trailing slash keeps any path in the base address when relative paths are appended.
    /// </summary>
    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;
        return new Uri(address.TrimEnd('/') + "/", UriKind.Absolute);
    }
}
