using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional. Used verbatim as the API base address instead of the one derived from <see cref="Subdomain"/>;
    /// required for sites outside the default US environment.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Describes the first configuration problem, or returns null when the settings are usable.</summary>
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

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? null
                : $"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.";
        }

        // The subdomain decides which host receives the API key, so it must be a plain DNS label.
        return Regex.IsMatch(Subdomain, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\z")
            ? null
            : $"{SectionName}:{nameof(Subdomain)} is not set to a valid site subdomain (and {SectionName}:{nameof(BaseUrl)} is not set).";
    }

    /// <summary>The API base address, ending in a slash so relative paths are appended to it.</summary>
    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;
        return new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
    }
}
