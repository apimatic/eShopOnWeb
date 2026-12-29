using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret - user-secrets / environment only).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional: used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional: plan handle used when a subscribe request names none.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// Optional: collection method for new subscriptions (remittance | invoice | automatic | prepaid).
    /// Defaults to remittance: no payment method is captured, Maxio invoices the customer.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    public static string? Validate(MaxioOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.ApiKey)) return "Maxio:ApiKey is not configured (set it via user-secrets or environment).";
        if (string.IsNullOrWhiteSpace(o.Subdomain)) return "Maxio:Subdomain is not configured.";
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) return "Maxio:ProductFamilyHandle is not configured.";
        if (!string.IsNullOrWhiteSpace(o.PaymentCollectionMethod)
            && !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(o.PaymentCollectionMethod, out _))
            return "Maxio:PaymentCollectionMethod is not a known collection method.";
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            return "Maxio:BaseUrl must be an absolute URL when set.";
        return null;
    }
}
