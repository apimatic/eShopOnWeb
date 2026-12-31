using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Keep the API key in user secrets or a secret store.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public Uri? ResolveBaseAddress()
    {
        var url = !string.IsNullOrWhiteSpace(BaseUrl) ? BaseUrl.Trim()
            : !string.IsNullOrWhiteSpace(Subdomain) ? $"https://{Subdomain.Trim()}.chargify.com"
            : null;

        // The trailing slash keeps any path in the base address when request paths are appended.
        return url is not null && Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ? uri : null;
    }

    public IReadOnlyList<string> FindMissingSettings()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (ResolveBaseAddress() is null) missing.Add($"{SectionName}:{nameof(Subdomain)} (or a valid {SectionName}:{nameof(BaseUrl)})");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        return missing;
    }
}
