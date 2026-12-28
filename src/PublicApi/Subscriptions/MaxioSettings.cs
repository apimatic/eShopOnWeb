namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio" configuration section. No values are hard-coded; the ApiKey belongs in user-secrets
/// (development) or the deployment's secret store.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the names of the settings that are missing; empty when valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{CONFIG_NAME}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{CONFIG_NAME}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            missing.Add($"{CONFIG_NAME}:{nameof(Subdomain)} (or {CONFIG_NAME}:{nameof(BaseUrl)})");
        return missing;
    }
}
