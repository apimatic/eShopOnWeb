namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Configuration;

/// <summary>
/// The four Maxio binding keys. No value in this class has a default: every deployment supplies
/// its own site and catalog through configuration (environment variables or user-secrets).
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}
