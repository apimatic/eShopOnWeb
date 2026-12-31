using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings from the "Maxio" configuration section. Secrets come from user-secrets or the
/// environment, never from files in the repository.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// How new subscriptions are collected. "remittance" (invoice the customer) is the default because
    /// the shop captures no card, and "automatic" signups fail without a payment method on file.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public int TimeoutSeconds { get; set; } = 30;

    public string[] MissingSettings()
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
        {
            missing.Add($"{SectionName}:{nameof(Subdomain)}");
        }

        return missing.ToArray();
    }

    public Uri ResolveBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain?.Trim()}.chargify.com"
            : BaseUrl.Trim();

        // Without the trailing slash, relative request paths would replace the last path segment.
        if (!address.EndsWith('/'))
        {
            address += "/";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException(
                $"{SectionName}:{nameof(BaseUrl)} or {SectionName}:{nameof(Subdomain)} does not form a valid URL.");
        }

        return uri;
    }
}
