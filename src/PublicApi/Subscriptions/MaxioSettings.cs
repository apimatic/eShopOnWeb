using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio:" configuration section. Secrets (ApiKey) live in user-secrets / environment, never in files.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Budget for one whole endpoint call (all Maxio calls it makes).</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    /// <summary>
    /// Collection method for new subscriptions. Plans here need no stored payment method, so invoice-style
    /// collection ("remittance" on Relationship Invoicing sites, "invoice" on statement sites) is the default.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Maxio:ApiKey is not configured (set it with dotnet user-secrets or environment).";
        if (string.IsNullOrWhiteSpace(s.Subdomain)) return "Maxio:Subdomain is not configured.";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) return "Maxio:ProductFamilyHandle is not configured.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl)
            && !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            return "Maxio:BaseUrl must be an absolute http(s) URL when set.";
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod, out _)) return "Maxio:PaymentCollectionMethod must be automatic, remittance, prepaid or invoice.";
        if (s.CallBudgetSeconds <= 0) return "Maxio:CallBudgetSeconds must be positive.";
        return null;
    }
}
