using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. Supply them through
/// user-secrets or environment variables; never commit values.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used as the API base address instead of one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names of required settings that are absent.</summary>
    public string[] MissingSettings()
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:{nameof(Subdomain)}");
        return missing.ToArray();
    }

    public Uri GetBaseAddress()
    {
        // Server template from the OpenAPI specification: https://{site}.chargify.com
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain!.Trim()}.chargify.com" : BaseUrl.Trim();

        // The trailing slash keeps any path in BaseUrl when relative paths are appended.
        return Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? uri
                : throw new UriFormatException($"{SectionName}:{nameof(BaseUrl)} or {SectionName}:{nameof(Subdomain)} is not a valid address");
    }
}
