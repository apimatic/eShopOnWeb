using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Configuration options for the Maxio (Advanced Billing) integration.
/// Bound from the "Maxio" configuration section. Never hard-code credential values;
/// populate via .NET user-secrets (development) or environment variables / key vault (production).
/// </summary>
public class MaxioOptions
{
    /// <summary>
    /// Name of the configuration section this options class binds to.
    /// </summary>
    public const string ConfigurationSectionName = "Maxio";

    /// <summary>
    /// Maxio API key (used as the Basic-auth username, with "X" as the password).
    /// Configuration key: Maxio:ApiKey (source environment variable: MAXIO_API_KEY).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain, e.g. the sandbox site subdomain.
    /// Configuration key: Maxio:Subdomain (source environment variable: MAXIO_SITE_SUBDOMAIN).
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscribable plans.
    /// Configuration key: Maxio:ProductFamilyHandle (source environment variable: MAXIO_DEFAULT_PRODUCT_FAMILY).
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim instead of
    /// deriving https://{Subdomain}.chargify.com.
    /// Configuration key: Maxio:BaseUrl.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional payment collection method passed at subscription signup
    /// ("automatic", "remittance", "prepaid" on Relationship Invoicing sites;
    /// "automatic"/"invoice" on legacy Statements sites). When omitted, the site's
    /// default applies. eShopOnWeb does not capture card details via Billing.js, so
    /// sites that require a payment method at signup should use "remittance"
    /// (invoice-based collection) — otherwise signup is rejected with 422
    /// "No payment method was on file".
    /// Configuration key: Maxio:PaymentCollectionMethod.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>
    /// Resolves the Maxio API base address: <see cref="BaseUrl"/> verbatim when set,
    /// otherwise derived from <see cref="Subdomain"/>.
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio configuration is incomplete: set Maxio:BaseUrl or Maxio:Subdomain " +
                "(populated from the MAXIO_SITE_SUBDOMAIN environment variable).");
        }

        return $"https://{Subdomain.TrimEnd('.')}.chargify.com";
    }
}