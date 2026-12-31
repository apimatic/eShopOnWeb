using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. <see cref="ApiKey"/> is a secret: supply it through user-secrets,
/// environment variables or a vault, never through a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site's subdomain, i.e. "acme" for https://acme.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Replaces the address derived from <see cref="Subdomain"/>, e.g. for sites hosted in the EU.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The API base address, always with a trailing slash so that relative paths are appended to it.</summary>
    public Uri GetApiBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();
        return new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
    }
}
