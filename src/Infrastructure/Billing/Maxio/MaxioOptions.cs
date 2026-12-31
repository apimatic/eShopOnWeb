using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section. Keep values in user secrets or the
/// environment, never in source control.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional. "remittance" bills by invoice, which needs no card on file. Sites on the legacy
    /// Statements architecture call this "invoice".
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public int TimeoutSeconds { get; set; } = 30;

    public string ResolveBaseUrl() =>
        string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;

    public IReadOnlyList<string> MissingSettings()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            missing.Add($"{SectionName}:{nameof(ApiKey)}");
        }

        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
        {
            missing.Add($"{SectionName}:{nameof(Subdomain)}");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        }

        return missing;
    }
}
