using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings from the "Maxio" configuration section. Keep the API key in user-secrets or a secret store.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the Maxio site, e.g. "acme" for https://acme.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address. When set it is used instead of the one derived from <see cref="Subdomain"/>
    /// (needed for EU-hosted sites, gateways and test doubles).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Lists what is wrong with the settings. Empty when they are usable.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SectionName}:{nameof(ApiKey)} is not set.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) problems.Add($"{SectionName}:{nameof(ProductFamilyHandle)} is not set.");

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                problems.Add($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(Subdomain))
        {
            problems.Add($"{SectionName}:{nameof(Subdomain)} is not set.");
        }
        else if (!Regex.IsMatch(Subdomain, "^[A-Za-z0-9-]+$"))
        {
            problems.Add($"{SectionName}:{nameof(Subdomain)} must contain only letters, digits and hyphens.");
        }

        return problems;
    }

    /// <summary>The API base address. Only meaningful when <see cref="Validate"/> reports no problems.</summary>
    public Uri GetBaseAddress()
    {
        var url = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;

        // Without the trailing slash, relative request paths would replace the last segment of a base path.
        return new Uri(url.EndsWith('/') ? url : url + "/");
    }
}
