using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used as the API base address instead of the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && TryGetBaseAddress(out _);

    public bool TryGetBaseAddress([NotNullWhen(true)] out Uri? baseAddress)
    {
        baseAddress = null;
        string url;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            url = BaseUrl.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain) && Regex.IsMatch(Subdomain.Trim(), "^[A-Za-z0-9-]+$"))
        {
            // Production server template of the Maxio Advanced Billing OpenAPI specification.
            url = $"https://{Subdomain.Trim()}.chargify.com";
        }
        else
        {
            return false;
        }

        // The trailing slash keeps any path of the base address when relative paths are resolved.
        return Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out baseAddress)
            && (baseAddress.Scheme == Uri.UriSchemeHttps || baseAddress.Scheme == Uri.UriSchemeHttp);
    }
}
