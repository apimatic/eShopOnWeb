using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing settings. Keep <see cref="ApiKey"/> in user-secrets or the environment, never in source.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address, used as-is instead of the one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <returns>What is wrong with the settings, or null when they are usable.</returns>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return $"{SectionName}:{nameof(ApiKey)} is not set.";
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) return $"{SectionName}:{nameof(ProductFamilyHandle)} is not set.";
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            return $"Either {SectionName}:{nameof(Subdomain)} or {SectionName}:{nameof(BaseUrl)} must be set.";
        }

        return Uri.TryCreate(GetBaseAddress(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? null
            : $"{SectionName}:{nameof(BaseUrl)} or {SectionName}:{nameof(Subdomain)} does not form a valid HTTP address.";
    }

    public string GetBaseAddress()
        => string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;
}
