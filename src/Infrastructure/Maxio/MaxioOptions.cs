namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration, bound from the "Maxio"
/// configuration section. None of these values are hard-coded; they are supplied through
/// user-secrets (development), appsettings overrides, or environment variables.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio API key (sent as the Basic-auth username; the password is the literal "X").
    /// Configuration key: <c>Maxio:ApiKey</c> (environment: <c>MAXIO_API_KEY</c>).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain used to derive the API base address
    /// (<c>https://{subdomain}.chargify.com</c>) when <see cref="BaseUrl"/> is not set.
    /// Configuration key: <c>Maxio:Subdomain</c> (environment: <c>MAXIO_SITE_SUBDOMAIN</c>).
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the Maxio product family that contains the subscribable plans.
    /// Configuration key: <c>Maxio:ProductFamilyHandle</c> (environment: <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c>).
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim instead of
    /// deriving one from <see cref="Subdomain"/> (e.g. for EU-hosted sites or proxies).
    /// Configuration key: <c>Maxio:BaseUrl</c>.
    /// </summary>
    public string? BaseUrl { get; set; }
}