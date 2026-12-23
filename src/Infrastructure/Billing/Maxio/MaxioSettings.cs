using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section. The API key is a secret: supply it through
/// user secrets, environment variables or a vault, never through a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The Maxio site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address. When set it is used as is instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Returns what is wrong with the settings, or an empty list when they are usable.
    /// Messages name settings but never include their values.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            problems.Add($"{SectionName}:{nameof(ApiKey)} is missing");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            problems.Add($"{SectionName}:{nameof(ProductFamilyHandle)} is missing");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                problems.Add($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL");
            }
        }
        else if (string.IsNullOrWhiteSpace(Subdomain))
        {
            problems.Add($"{SectionName}:{nameof(Subdomain)} is missing");
        }
        else if (!Regex.IsMatch(Subdomain, "^[A-Za-z0-9-]+$"))
        {
            // The subdomain becomes part of the host the API key is sent to.
            problems.Add($"{SectionName}:{nameof(Subdomain)} may only contain letters, digits and hyphens");
        }

        return problems;
    }

    public string GetBaseAddress() =>
        string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain}.chargify.com"
            : BaseUrl;
}
