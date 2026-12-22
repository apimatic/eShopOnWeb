namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. None of these values is ever hard-coded:
/// the same build must run against a different Maxio site and catalog.
/// Feed them from the environment (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN,
/// MAXIO_DEFAULT_PRODUCT_FAMILY) via user-secrets / environment variables / appsettings.
/// </summary>
public class MaxioBillingOptions
{
    /// <summary>Maxio Chargify API key — the Basic-auth username. Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain used to derive the API base URL. Required unless BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the subscription plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: used verbatim as the API base address instead of deriving one from Subdomain.</summary>
    public string? BaseUrl { get; set; }
}