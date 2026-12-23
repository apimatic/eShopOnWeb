using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Settings bound from the <c>Maxio</c> configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address in place of the one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// How subscriptions are billed. The store captures no cards, so the default is invoice billing
    /// (<c>remittance</c>); <c>automatic</c> signups are refused without a payment method on file.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public int TimeoutSeconds { get; set; } = 30;

    public IReadOnlyList<string> MissingSettings()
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

    public Uri? ResolveBaseAddress()
    {
        var address = !string.IsNullOrWhiteSpace(BaseUrl) ? BaseUrl.Trim()
            : !string.IsNullOrWhiteSpace(Subdomain) ? $"https://{Subdomain.Trim()}.chargify.com"
            : null;

        // Without the trailing slash, resolving a relative path would drop the last segment of the base.
        return address is null ? null : new Uri(address.TrimEnd('/') + "/", UriKind.Absolute);
    }
}
