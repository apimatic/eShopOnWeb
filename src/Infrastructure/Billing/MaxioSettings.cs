using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The Maxio site; determines the API address unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>The product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address instead of the one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();

        // Without a trailing slash, resolving a relative path would drop the last segment of a base URL with a path.
        return new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
    }

    internal bool HasCredentials => !string.IsNullOrWhiteSpace(ApiKey);

    internal bool HasProductFamily => !string.IsNullOrWhiteSpace(ProductFamilyHandle);

    internal bool HasValidAddress => string.IsNullOrWhiteSpace(BaseUrl)
        ? Regex.IsMatch(Subdomain ?? "", "^[A-Za-z0-9-]+$")
        : Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}
