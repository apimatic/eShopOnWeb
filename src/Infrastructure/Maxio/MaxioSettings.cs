using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bound from the <c>Maxio</c> configuration section. Supply the values through user-secrets,
/// environment variables (<c>Maxio__ApiKey</c>, ...) or a secret store; never through appsettings files.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The Maxio site subdomain. Ignored when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>The product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used instead of the one derived from the subdomain
    /// (for example an EU-hosted site or a local stub).
    /// </summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && GetBaseAddress() is not null;

    public Uri? GetBaseAddress()
    {
        var url = !string.IsNullOrWhiteSpace(BaseUrl) ? BaseUrl.Trim()
            : !string.IsNullOrWhiteSpace(Subdomain) ? $"https://{Subdomain.Trim()}.chargify.com"
            : null;
        if (url is null) return null;

        // The trailing slash keeps any path in the base address when request paths are appended to it.
        return Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var address)
            && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
            ? address
            : null;
    }
}
