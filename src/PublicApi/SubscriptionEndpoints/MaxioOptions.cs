using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Settings bound from the "Maxio" configuration section. No value is hard-coded anywhere; secrets come from
/// user-secrets / environment / the deployment's secret store.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Maxio:ApiKey).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (Maxio:Subdomain).</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this app offers (Maxio:ProductFamilyHandle).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address; when set it is used verbatim instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional (Maxio:PaymentCollectionMethod). How new subscriptions are collected; the default "remittance"
    /// needs no card on file. Use "automatic" only when a payment method is captured elsewhere,
    /// or "invoice" on a legacy Statements site.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Throws at startup, naming the missing key (never its value).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the deployment's secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(PaymentCollectionMethod, out _))
            throw new InvalidOperationException("Maxio:PaymentCollectionMethod is not a known collection method.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
    }
}
