using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Settings from the "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>API key of the Maxio site. A secret: supply it through user-secrets or the environment.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the Maxio site. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used as is instead of the one derived from <see cref="Subdomain"/>.
    /// Needed, for example, for sites hosted in the EU.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The address requests are resolved against, or null if it is not (properly) configured.
    /// </summary>
    public Uri? GetBaseAddress()
    {
        var url = !string.IsNullOrWhiteSpace(BaseUrl) ? BaseUrl.Trim()
            : !string.IsNullOrWhiteSpace(Subdomain) ? $"https://{Subdomain.Trim()}.chargify.com"
            : null;

        // Without a trailing slash, the last path segment would be lost when resolving relative addresses.
        return url is not null
            && Uri.TryCreate(url.EndsWith('/') ? url : url + "/", UriKind.Absolute, out var address)
            && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
            ? address
            : null;
    }

    /// <summary>
    /// Names of the settings that are missing or invalid.
    /// </summary>
    public IReadOnlyList<string> GetInvalidSettings()
    {
        var invalid = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) invalid.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) invalid.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (GetBaseAddress() is null)
        {
            invalid.Add($"{SectionName}:{(string.IsNullOrWhiteSpace(BaseUrl) ? nameof(Subdomain) : nameof(BaseUrl))}");
        }
        return invalid;
    }
}
