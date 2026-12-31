using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings of the Maxio Advanced Billing integration, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl;
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain) && Regex.IsMatch(Subdomain, "^[A-Za-z0-9-]+$"))
        {
            address = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            return null;
        }

        // Without the trailing slash, relative request paths would replace the last segment of the address.
        if (!address.EndsWith('/')) address += "/";

        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? uri
                : null;
    }

    /// <summary>Names of the settings that are missing or invalid. Never includes their values.</summary>
    public IReadOnlyList<string> GetConfigurationErrors()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) errors.Add($"{SectionName}:{nameof(ApiKey)} is not set");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) errors.Add($"{SectionName}:{nameof(ProductFamilyHandle)} is not set");
        if (GetBaseAddress() is null)
        {
            errors.Add(string.IsNullOrWhiteSpace(BaseUrl)
                ? $"{SectionName}:{nameof(Subdomain)} is missing or invalid"
                : $"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL");
        }
        return errors;
    }
}
