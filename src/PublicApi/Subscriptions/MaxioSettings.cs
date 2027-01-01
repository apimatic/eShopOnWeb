using System;
using System.Linq;
namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret — user-secrets / environment / secret store only).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain; used to derive the API base address unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this app offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional: collection method sent on signup (remittance | invoice | automatic | prepaid).
    /// Default "remittance" (invoice-billed, no card capture). Use "invoice" on a statement-architecture site.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt timeout for a Maxio call.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Budget for one Maxio call including retries.</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    public void Validate()
    {
        if (!string.IsNullOrWhiteSpace(PaymentCollectionMethod) &&
            !new[] { "remittance", "invoice", "automatic", "prepaid" }.Contains(PaymentCollectionMethod.Trim().ToLowerInvariant()))
            throw new InvalidOperationException("Maxio:PaymentCollectionMethod must be remittance, invoice, automatic or prepaid.");
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets, environment (Maxio__ApiKey) or your secret store.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
    }
}
