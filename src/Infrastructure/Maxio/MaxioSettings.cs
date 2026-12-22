namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bindings for the "Maxio" configuration section. Values arrive via user-secrets / environment
/// (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY) — never hard-coded.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Basic auth username). Required — the host refuses to start without it.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (e.g. the sandbox site). Required — derives the API base address.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the offered subscription plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}