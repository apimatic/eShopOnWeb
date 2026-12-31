using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// The "Maxio" configuration section. Supply values through user-secrets or the environment.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used instead of the US address derived from the subdomain
    /// (for example, an EU-hosted site).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names (never values) of the settings that are missing or unusable.</summary>
    public IReadOnlyList<string> Problems()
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
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                problems.Add($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) address");
            }
        }
        // Restricted to a single host label so that it cannot redirect credentials to another host.
        else if (string.IsNullOrWhiteSpace(Subdomain) || !Regex.IsMatch(Subdomain, @"^[A-Za-z0-9-]+\z"))
        {
            problems.Add($"{SectionName}:{nameof(Subdomain)} is missing or is not a site subdomain");
        }

        return problems;
    }

    /// <summary>Call only when <see cref="Problems"/> is empty.</summary>
    public Uri ResolveBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;

        // Without the trailing slash, relative request paths would replace the last path segment.
        return new Uri(address.EndsWith('/') ? address : address + "/", UriKind.Absolute);
    }
}
