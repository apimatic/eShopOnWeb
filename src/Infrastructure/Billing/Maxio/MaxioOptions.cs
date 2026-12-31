using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the <c>Maxio</c> configuration section. Keep the values in user-secrets or the
/// environment, never in appsettings.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The API base address: <see cref="BaseUrl"/> if set, otherwise the spec's production server
    /// <c>https://{site}.chargify.com</c>. Null when neither yields a usable address.
    /// </summary>
    public Uri? ResolveBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain) && Regex.IsMatch(Subdomain.Trim(), "^[A-Za-z0-9-]+$"))
        {
            address = $"https://{Subdomain.Trim()}.chargify.com";
        }
        else
        {
            return null;
        }

        // Without the trailing slash, HttpClient would drop the last path segment of an override.
        if (!address.EndsWith('/'))
        {
            address += "/";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }

    /// <summary>The configuration keys that still need a value.</summary>
    public IReadOnlyList<string> MissingSettings()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            missing.Add($"{SectionName}:{nameof(ApiKey)}");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        }

        if (ResolveBaseAddress() is null)
        {
            missing.Add($"{SectionName}:{nameof(Subdomain)} (or {SectionName}:{nameof(BaseUrl)})");
        }

        return missing;
    }
}
