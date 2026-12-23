using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section. Keep the API key in user secrets
/// or the environment, never in a file in the repository.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// How new subscriptions are collected. eShopOnWeb captures no card, so the default is
    /// invoice billing ("remittance"). Sites on the legacy statements architecture call it "invoice".
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>
    /// The address requests are sent to, or null if neither setting gives a usable one.
    /// Always ends in "/" so that relative request paths are appended to it.
    /// </summary>
    public Uri? GetBaseAddress()
    {
        string url;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            url = BaseUrl;
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain) && Uri.CheckHostName(Subdomain) == UriHostNameType.Dns)
        {
            url = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            return null;
        }

        if (!url.EndsWith('/')) url += "/";

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }

    /// <summary>Names the settings that still need a value.</summary>
    public IReadOnlyList<string> GetMissingSettings()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (GetBaseAddress() is null) missing.Add($"{SectionName}:{nameof(Subdomain)} (or {SectionName}:{nameof(BaseUrl)})");
        return missing;
    }

    public bool TryGetMissingSettings([NotNullWhen(true)] out string? description)
    {
        var missing = GetMissingSettings();
        description = missing.Count == 0 ? null : string.Join(", ", missing);
        return description is not null;
    }
}
