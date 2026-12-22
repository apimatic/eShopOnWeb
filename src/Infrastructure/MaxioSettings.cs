namespace Microsoft.eShopWeb.Infrastructure;

/// <summary>
/// Bound from the "Maxio" configuration section. The values are secrets/environment-specific
/// and are never hard-coded: they arrive via .NET user-secrets (development), environment
/// variables or the deployment's secret store. See the Maxio integration plan for the keys.
/// </summary>
public class MaxioSettings
{
    /// <summary>The Maxio Chargify API key (Basic auth username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The Maxio site subdomain used to derive the API base URL. Required unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Optional verbatim API base address. When set it is used as-is instead of the URL derived
    /// from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>The product family whose products are the subscription plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }
}