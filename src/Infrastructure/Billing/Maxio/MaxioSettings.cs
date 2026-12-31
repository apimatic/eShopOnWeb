using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Overrides the address otherwise derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    public bool TryGetBaseAddress(out Uri? baseAddress)
    {
        baseAddress = null;
        string url;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            url = BaseUrl;
        }
        else if (Subdomain is not null && Regex.IsMatch(Subdomain, "^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$"))
        {
            url = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            return false;
        }

        // Without the trailing slash, relative request paths would replace the last segment.
        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        return Uri.TryCreate(url, UriKind.Absolute, out baseAddress)
            && (baseAddress.Scheme == Uri.UriSchemeHttps || baseAddress.Scheme == Uri.UriSchemeHttp);
    }

    /// <summary>Names of the settings that are missing or unusable. Never includes values.</summary>
    public string? DescribeProblem()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return $"{SECTION_NAME}:{nameof(ApiKey)} is not set";
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) return $"{SECTION_NAME}:{nameof(ProductFamilyHandle)} is not set";
        if (!TryGetBaseAddress(out _)) return $"{SECTION_NAME}:{nameof(Subdomain)} or {SECTION_NAME}:{nameof(BaseUrl)} is missing or invalid";
        return null;
    }
}
