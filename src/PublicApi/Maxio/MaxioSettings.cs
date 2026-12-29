using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section. Nothing here has a hard-coded default that points at a site or catalog.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Maxio:ApiKey). Keep in user-secrets / a secret store.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (Maxio:Subdomain). Not needed when BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family holding the offered plans (Maxio:ProductFamilyHandle).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override. When set it is used verbatim as the API base address (Maxio:BaseUrl).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional: "Us" (default) or "Eu". Only selects the derived host when BaseUrl is not set.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Optional collection method for new subscriptions: "remittance" (default; no card capture, invoiced),
    /// "automatic", "prepaid" or "invoice" (legacy statement sites).
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Whole-call budget for one Maxio operation, in seconds.</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    /// <summary>Fails fast with a message naming the missing key (never its value).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(PaymentCollectionMethod?.Trim().ToLowerInvariant(), out _))
            throw new InvalidOperationException("Maxio:PaymentCollectionMethod must be one of automatic, remittance, prepaid, invoice.");
        if (CallBudgetSeconds <= 0)
            throw new InvalidOperationException("Maxio:CallBudgetSeconds must be positive.");
    }
}
