using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The Maxio site, as in https://{subdomain}.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used verbatim instead of the one derived from <see cref="Subdomain"/>.
    /// Needed for sites hosted outside the US environment.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>The API base address, without a trailing slash.</summary>
    public string GetBaseAddress() =>
        (string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim()).TrimEnd('/');

    /// <summary>Describes what is wrong with these settings, or returns null when they are usable.</summary>
    public string? FindProblem()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            return $"{SectionName}:{nameof(ApiKey)} is not set.";
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            return $"{SectionName}:{nameof(ProductFamilyHandle)} is not set.";
        }

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.CheckHostName($"{Subdomain}.chargify.com") == UriHostNameType.Dns
                ? null
                : $"{SectionName}:{nameof(Subdomain)} is not set to a valid subdomain, and {SectionName}:{nameof(BaseUrl)} is not set.";
        }

        return Uri.TryCreate(GetBaseAddress(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? null
                : $"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.";
    }
}
