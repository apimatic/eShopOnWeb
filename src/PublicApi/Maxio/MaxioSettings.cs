using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section. No values are hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional: plan handle used when a subscribe request names none.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>Total time budget for one operation (all provider calls it makes).</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    /// <summary>Per-attempt timeout for one provider call.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    public int MaxCatalogPages { get; set; } = 10;

    /// <summary>Collection method for new subscriptions (no card capture): remittance (default), invoice, automatic, prepaid.</summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Fail fast: throws (naming the key, never the value) when configuration is unusable.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it via user-secrets or the host's configuration).");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (or set Maxio:BaseUrl).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL.");
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(PaymentCollectionMethod, out _))
            throw new InvalidOperationException("Maxio:PaymentCollectionMethod is not a known collection method.");
        if (CallBudgetSeconds <= 0 || AttemptTimeoutSeconds <= 0 || MaxCatalogPages <= 0)
            throw new InvalidOperationException("Maxio timeout/paging settings must be positive.");
    }
}
