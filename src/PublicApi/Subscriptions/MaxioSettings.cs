using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio" configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret: user-secrets / environment, never the repo).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain; used to derive the base address when BaseUrl is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this app offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// How new subscriptions are collected: automatic | remittance | prepaid | invoice (must be valid for the site's
    /// architecture). Defaults to "remittance" so a subscription is created without a payment method on file; blank
    /// leaves the choice to the Maxio site default.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt timeout of one Maxio HTTP attempt.</summary>
    [Range(1, 120)]
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget of a read endpoint (all attempts, all pages).</summary>
    [Range(1, 300)]
    public int ReadBudgetSeconds { get; set; } = 25;

    /// <summary>Total budget of the subscribe flow (plan list + up to 3 Maxio calls).</summary>
    [Range(1, 300)]
    public int SubscribeBudgetSeconds { get; set; } = 45;

    /// <summary>Plan listing page cap (200 plans per page).</summary>
    [Range(1, 50)]
    public int MaxPlanPages { get; set; } = 5;

    /// <summary>A Pending claim older than this is considered abandoned and is reconciled.</summary>
    [Range(1, 1440)]
    public int StaleClaimMinutes { get; set; } = 2;

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Maxio:ApiKey is not configured.";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) return "Maxio:ProductFamilyHandle is not configured.";
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            return "Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !System.Uri.TryCreate(s.BaseUrl, System.UriKind.Absolute, out _))
            return "Maxio:BaseUrl is not an absolute URL.";
        if (!string.IsNullOrWhiteSpace(s.PaymentCollectionMethod)
            && !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod, out _))
            return "Maxio:PaymentCollectionMethod is not one of automatic, remittance, prepaid, invoice.";
        return null;
    }
}
