namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the "Maxio" configuration section. No values live in the repository:
/// supply them through user-secrets or environment variables (Maxio__ApiKey, ...).
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (HTTP Basic username).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans are offered.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the names of the settings that are missing/invalid (never their values).</summary>
    public static bool IsValid(MaxioOptions o, out string error)
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) problems.Add($"{SectionName}:{nameof(ApiKey)} is not configured");
        if (string.IsNullOrWhiteSpace(o.Subdomain)) problems.Add($"{SectionName}:{nameof(Subdomain)} is not configured");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) problems.Add($"{SectionName}:{nameof(ProductFamilyHandle)} is not configured");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(System.Uri.TryCreate(o.BaseUrl, System.UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            problems.Add($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL when set");
        error = string.Join("; ", problems);
        return problems.Count == 0;
    }
}
