namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Bound from the "Maxio" configuration section. Keep the values in user-secrets (development) or the
/// deployment's secret store, never in a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address instead of the one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}
