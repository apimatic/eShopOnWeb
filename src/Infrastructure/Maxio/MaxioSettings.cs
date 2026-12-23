using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The Maxio site, e.g. "acme" for https://acme.chargify.com.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional API base address, used as is instead of the one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The API base address, always with a trailing slash so that relative paths are appended to it.
    /// </summary>
    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();
        return new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
    }
}
