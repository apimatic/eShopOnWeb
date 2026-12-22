namespace Microsoft.eShopWeb.ApplicationCore;

/// <summary>
/// Bound from the "Maxio" configuration section (keys: Maxio:ApiKey, Maxio:Subdomain,
/// Maxio:ProductFamilyHandle, Maxio:BaseUrl). Values are supplied by the deployment's
/// secret store (dev: .NET user-secrets fed from MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN /
/// MAXIO_DEFAULT_PRODUCT_FAMILY environment variables); no value is ever hard-coded.
/// </summary>
public class MaxioSettings
{
    /// <summary>Maxio Chargify API key (Basic auth username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain used to derive the API base URL. Required.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans are offered. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override: when set, used verbatim as the API base address instead of
    /// deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }
}