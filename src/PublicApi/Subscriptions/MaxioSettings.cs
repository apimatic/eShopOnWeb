using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>Optional: Maxio payment_collection_method for new subscriptions (automatic|remittance|prepaid|invoice). Defaults to remittance: no card needed.</summary>
    public string? PaymentCollectionMethod { get; set; }
    /// <summary>Optional: plan used when POST /api/subscriptions carries no planHandle.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>Returns the names of the settings that are missing or invalid (never their values).</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{CONFIG_NAME}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(Subdomain)) problems.Add($"{CONFIG_NAME}:{nameof(Subdomain)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) problems.Add($"{CONFIG_NAME}:{nameof(ProductFamilyHandle)}");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add($"{CONFIG_NAME}:{nameof(BaseUrl)} (must be an absolute http(s) URL)");
        if (!string.IsNullOrWhiteSpace(PaymentCollectionMethod) &&
            !MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(PaymentCollectionMethod, out _))
            problems.Add($"{CONFIG_NAME}:{nameof(PaymentCollectionMethod)}");
        return problems;
    }
}
