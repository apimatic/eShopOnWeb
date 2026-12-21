using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional override: when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>
    /// Optional: collection method sent on new subscriptions (automatic, remittance, prepaid, invoice).
    /// Defaults to remittance so plans that need no payment method can be subscribed without card capture;
    /// it must be valid for the Maxio site's billing architecture.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public static bool IsValid(MaxioSettings s) => Validate(s) is null;

    /// <summary>Returns a message naming the missing key(s) (never a value), or null when valid.</summary>
    public static string? Validate(MaxioSettings s)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add("Maxio:ApiKey");
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) missing.Add("Maxio:ProductFamilyHandle");
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            missing.Add("Maxio:Subdomain (required unless Maxio:BaseUrl is set)");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            missing.Add("Maxio:BaseUrl (not an absolute URL)");
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod?.Trim().ToLowerInvariant(), out _))
            missing.Add("Maxio:PaymentCollectionMethod (not one of automatic, remittance, prepaid, invoice)");
        return missing.Count == 0 ? null : "Maxio configuration is missing or invalid: " + string.Join(", ", missing);
    }
}
