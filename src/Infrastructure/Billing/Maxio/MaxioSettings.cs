using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section. Keep values out of source control.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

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

    public void EnsureConfigured()
    {
        var missing = MissingKeys();
        if (missing.Count > 0)
        {
            throw new BillingConfigurationException($"Maxio is not configured. Missing: {string.Join(", ", missing)}.");
        }
    }

    /// <summary>The API root, without a trailing slash.</summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                throw new BillingConfigurationException($"{SectionName}:{nameof(BaseUrl)} is not an absolute HTTP(S) URL.");
            }

            return BaseUrl.TrimEnd('/');
        }

        // The subdomain becomes part of the host that receives the API key, so allow only a DNS label.
        if (Subdomain is null || !Regex.IsMatch(Subdomain, "^[A-Za-z0-9-]+$"))
        {
            throw new BillingConfigurationException($"{SectionName}:{nameof(Subdomain)} is not a valid site subdomain.");
        }

        // Server template from the OpenAPI specification: https://{site}.chargify.com
        return $"https://{Subdomain}.chargify.com";
    }
}
