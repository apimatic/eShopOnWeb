namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the "Maxio:" configuration section. No value has a default that
/// points at a particular site or catalog.
/// </summary>
public class MaxioOptions
{
    public const string SECTION = "Maxio";

    /// <summary>Maxio API key (secret; user-secrets / environment / vault).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional: plan used by POST /api/subscriptions when the body names none.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// Optional: payment collection method sent when subscribing (automatic, remittance, prepaid, invoice).
    /// Defaults to remittance: the catalog plans do not require a payment method, so no card is captured
    /// and invoices are settled outside the storefront.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new System.InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets, environment or your secret store.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new System.InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new System.InvalidOperationException("Maxio:Subdomain is not configured (or set Maxio:BaseUrl).");
    }
}
