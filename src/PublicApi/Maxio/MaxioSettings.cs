using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. The ApiKey is a secret: supply it through
/// .NET user-secrets or the environment, never through a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain. Required unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this app offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for a Maxio request.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Total budget for one endpoint call, across every Maxio request it makes.</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Plan handle used when a subscribe request names none.</summary>
    public string DefaultPlanHandle { get; set; } = "eshop-pro";

    /// <summary>
    /// How new subscriptions are collected. The plans need no stored payment method, so the default is
    /// "remittance" (invoice, no card capture). Sites on the legacy Statements architecture use "invoice".
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Maxio:ApiKey is not configured (set it with dotnet user-secrets).";
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) return "Maxio:ProductFamilyHandle is not configured.";
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            return "Maxio:Subdomain is not configured (or set Maxio:BaseUrl).";
        return null;
    }
}
