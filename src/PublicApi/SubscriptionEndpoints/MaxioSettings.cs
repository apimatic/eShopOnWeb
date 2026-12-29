using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the "Maxio" configuration section. No value is hard-coded; secrets come from
/// user-secrets / the deployment's configuration provider (Maxio:ApiKey etc.).
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total budget for one endpoint request, across every Maxio call it makes.</summary>
    public int RequestBudgetSeconds { get; set; } = 30;

    public static bool IsValid(MaxioSettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.Subdomain)
        && !string.IsNullOrWhiteSpace(s.ProductFamilyHandle)
        && (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.IsWellFormedUriString(s.BaseUrl, UriKind.Absolute))
        && s.RequestBudgetSeconds > 0;
}
