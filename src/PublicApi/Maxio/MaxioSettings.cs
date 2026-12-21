using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Whole-handler budget for one request (all Maxio calls inside it).</summary>
    public int RequestBudgetSeconds { get; set; } = 30;
    /// <summary>Per-attempt HTTP timeout.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 8;
    /// <summary>Collection method sent on subscribe (remittance = no card needed; invoice/automatic also valid per site).</summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";
    public int MaxPlanPages { get; set; } = 10;

    /// <summary>Throws (host refuses to start) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with user-secrets or the host environment).");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)
             || BaseUrl.Contains('{') || BaseUrl.Contains('}')))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL without placeholders.");
        if (!MaxioAdvancedBilling.Models.Enums.CollectionMethod.TryGetKnownValue(PaymentCollectionMethod, out _))
            throw new InvalidOperationException("Maxio:PaymentCollectionMethod is not a known collection method.");
        if (RequestBudgetSeconds <= 0 || AttemptTimeoutSeconds <= 0 || MaxPlanPages <= 0)
            throw new InvalidOperationException("Maxio timeout/page settings must be positive.");
    }
}
