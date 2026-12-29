using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total time budget of one inbound request that talks to Maxio.</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Per-attempt timeout of a single Maxio HTTP call.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long the plan catalog is cached.</summary>
    public TimeSpan PlanCacheDuration { get; set; } = TimeSpan.FromSeconds(60);

    public static bool IsValid(MaxioSettings s, out string error)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) { error = "Maxio:ApiKey is not configured."; return false; }
        if (string.IsNullOrWhiteSpace(s.Subdomain)) { error = "Maxio:Subdomain is not configured."; return false; }
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) { error = "Maxio:ProductFamilyHandle is not configured."; return false; }
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
        { error = "Maxio:BaseUrl must be an absolute URL when set."; return false; }
        error = "";
        return true;
    }
}
