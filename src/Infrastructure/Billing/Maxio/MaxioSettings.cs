using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used verbatim as the API base address instead of the one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Configuration keys that are required but have no value.</summary>
    public IReadOnlyList<string> MissingKeys()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            missing.Add($"{SectionName}:{nameof(Subdomain)}");
        }
        return missing;
    }

    public Uri ResolveBaseAddress()
    {
        // The default follows the server template of the Maxio OpenAPI specification: https://{site}.chargify.com
        var address = string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain!.Trim()}.chargify.com"
            : BaseUrl;

        // Without a trailing slash, relative request paths would replace the last segment of the base path.
        return new Uri(address.EndsWith('/') ? address : address + "/", UriKind.Absolute);
    }
}
