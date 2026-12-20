namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// The four Maxio settings the application reads from the <c>Maxio:</c>
/// configuration section. No billing site, catalog or credential value is
/// hard-coded; every deployment supplies these through configuration.
/// </summary>
public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
}
