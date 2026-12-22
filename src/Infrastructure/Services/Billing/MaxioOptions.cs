namespace Microsoft.eShopWeb.Infrastructure.Services.Billing;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the
/// "Maxio" configuration section. None of these values belong in source control;
/// supply them via user-secrets (Development), environment variables, or another
/// external configuration provider.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio API key (environment variable: MAXIO_API_KEY). Used as the username
    /// of the HTTP Basic credential; Maxio expects the literal password "X".
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (environment variable: MAXIO_SITE_SUBDOMAIN).
    /// The API base URL is derived as https://{Subdomain}.chargify.com unless
    /// <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Optional full API base URL override (environment-independent). When set, it is
    /// used verbatim instead of deriving one from <see cref="Subdomain"/> — e.g. for
    /// EU-hosted sites (https://{Subdomain}.ebilling.maxio.com) or proxies.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscription plans
    /// (environment variable: MAXIO_DEFAULT_PRODUCT_FAMILY).
    /// Handles are stable across catalog re-seeds; numeric ids are not.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Payment collection method used when creating subscriptions:
    /// "remittance" (invoiced, no card captured) or "automatic" (charges a card on file).
    /// Defaults to "remittance" so subscribing works without card capture / 3-D Secure,
    /// matching plans seeded with "payment method not required".
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";
}