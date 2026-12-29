using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio" configuration section. Values come from user-secrets / the host's configuration
/// provider; nothing is hard-coded and nothing is read from the SDK's own environment variables.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional (default "remittance"): how Maxio collects payment for subscriptions created without a stored card.
    /// Use "remittance" on Relationship Invoicing sites, "invoice" on legacy statement-based sites; "automatic" needs a payment profile.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the names of the invalid keys (never their values).</summary>
    public static IReadOnlyList<string> Validate(MaxioSettings s)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) problems.Add($"{SectionName}:{nameof(ApiKey)} is not configured");
        if (string.IsNullOrWhiteSpace(s.Subdomain)) problems.Add($"{SectionName}:{nameof(Subdomain)} is not configured");
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) problems.Add($"{SectionName}:{nameof(ProductFamilyHandle)} is not configured");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL when set");
        if (!string.IsNullOrWhiteSpace(s.PaymentCollectionMethod) &&
            !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod, out _))
            problems.Add($"{SectionName}:{nameof(PaymentCollectionMethod)} is not a known collection method");
        return problems;
    }
}
