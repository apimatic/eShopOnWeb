using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Secrets (ApiKey) come from user-secrets or the host's
/// configuration provider, never from appsettings files.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio site API key (Maxio:ApiKey).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (Maxio:Subdomain). Not required when BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans (Maxio:ProductFamilyHandle).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional verbatim API base address override (Maxio:BaseUrl).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional plan handle used when a subscribe request names none (Maxio:DefaultPlanHandle).</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// Payment collection method sent when subscribing (Maxio:PaymentCollectionMethod): automatic, remittance, prepaid or invoice.
    /// Defaults to remittance (no card capture); valid values depend on the site's billing architecture.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Whole-request budget for one endpoint call, in seconds (Maxio:RequestBudgetSeconds).</summary>
    public int RequestBudgetSeconds { get; set; } = 60;

    /// <summary>Per-attempt SDK timeout, in seconds (Maxio:AttemptTimeoutSeconds).</summary>
    public int AttemptTimeoutSeconds { get; set; } = 30;

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            return "Maxio:ApiKey is not configured (set it with user-secrets or the configuration provider).";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle))
            return "Maxio:ProductFamilyHandle is not configured.";
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            return "Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl.Replace("{site}", "x"), UriKind.Absolute, out _))
            return "Maxio:BaseUrl is not a valid absolute URL.";
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod, out _))
            return "Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.";
        if (s.RequestBudgetSeconds <= 0 || s.AttemptTimeoutSeconds <= 0)
            return "Maxio timeouts must be positive.";
        return null;
    }
}
