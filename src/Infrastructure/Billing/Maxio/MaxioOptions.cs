using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Keep the values in user-secrets or the
/// environment, never in a file under source control.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Site subdomain. Ignored when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address. The default is the US environment,
    /// so EU-hosted sites must set this.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names of the settings that still need a value.</summary>
    public string[] MissingSettings()
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:{nameof(Subdomain)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        return missing.ToArray();
    }

    /// <summary>
    /// The server from the API contract (<c>https://{site}.chargify.com</c>) unless overridden.
    /// Returns null when neither setting yields an absolute http(s) address.
    /// </summary>
    public Uri? ResolveBaseAddress()
    {
        var address = !string.IsNullOrWhiteSpace(BaseUrl)
            ? BaseUrl.Trim()
            : string.IsNullOrWhiteSpace(Subdomain) ? null : $"https://{Subdomain.Trim()}.chargify.com";
        if (address is null) return null;

        // Without the trailing slash, a path in the override would be dropped when combining.
        if (!address.EndsWith('/')) address += "/";

        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }
}
