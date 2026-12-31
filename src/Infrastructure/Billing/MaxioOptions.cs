using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Used as the API base address instead of the one derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();

        // Without the trailing slash HttpClient would drop the last path segment of the base address.
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException($"{SectionName}:{nameof(BaseUrl)} or {SectionName}:{nameof(Subdomain)} does not form a valid URL.");
        }
        return uri;
    }

    /// <summary>
    /// Checked on first use rather than at startup, so that the rest of the API runs without billing being set up.
    /// </summary>
    public void EnsureComplete()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl)) missing.Add($"{SectionName}:{nameof(Subdomain)}");

        if (missing.Count > 0)
        {
            throw new BillingConfigurationException($"Missing billing settings: {string.Join(", ", missing)}.");
        }
    }
}
